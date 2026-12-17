"""Negative examples for the boundary checks run by build.ps1 and verify.ps1."""

from pathlib import Path
import tempfile
import unittest

from check_architecture import ROOT, check_cycles, check_managed, check_native


class ArchitectureTests(unittest.TestCase):
    def setUp(self):
        (ROOT / "artifacts").mkdir(exist_ok=True)
        temp = tempfile.TemporaryDirectory(dir=ROOT / "artifacts")
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)

    def write(self, name, contents=""):
        path = self.root / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(contents, encoding="utf-8-sig")

    def inspect(self):
        edges, errors = set(), []
        check_native(self.root / "Native", edges, errors)
        check_managed(self.root, edges, errors)
        check_cycles(edges, errors)
        return edges, "\n".join(errors)

    def test_retired_settings_do_not_return_as_editors(self):
        self.write("Native/TrafficMonitor/NativeSettingsBridge.h", 'Color(L"taskbar.transparent_color");')
        self.write("Native/TrafficMonitor/PluginSettingsBridge.h", 'Boolean("show_battery_in_tooltip");')
        self.write("Native/Builtins/Battery/Config.cpp", 'Read("show_battery_in_tooltip");')
        _, error = self.inspect()
        self.assertIn("obsolete settings control taskbar.transparent_color", error)
        self.assertEqual(error.count("obsolete settings control show_battery_in_tooltip"), 1)

    def test_card_host_cannot_form_a_cycle_through_a_bare_include(self):
        self.write("Native/TrafficMonitor/Host.h", '#include "../Cards/CardHost.h"')
        self.write("Native/Cards/CardHost.h", '# include "HOST.h"')
        edges, error = self.inspect()
        self.assertIn(("cards", "trafficmonitor"), edges)
        self.assertIn("Module cycle", error)
        self.assertIn("forbidden include", error)

    def test_private_card_headers_and_mfc_are_off_limits(self):
        self.write("Native/TrafficMonitor/Host.cpp", r'#include "..\Cards\CardWindow.h"')
        self.write("Native/Cards/CardWindow.h", "#include <afxwin.h>")
        _, error = self.inspect()
        self.assertIn("CardWindow.h", error)
        self.assertIn("MFC", error)

    def test_only_one_builtin_abi_is_allowed(self):
        self.write("Native/include/PluginInterface.h")
        self.write("Native/Builtins/include/PluginInterface.h")
        self.assertIn("duplicate ABI", self.inspect()[1])

    def test_settings_belong_to_winui_while_native_details_are_allowed(self):
        self.write("Native/TrafficMonitor/Info.h", "class CPluginInfoDlg : public CBaseDialog {};")
        self.assertEqual((set(), ""), self.inspect())
        self.write("Native/TrafficMonitor/Legacy.h", "class CPluginUpdateHelper {};")
        self.assertIn("retired settings path", self.inspect()[1])

    def test_shared_protocol_code_is_a_leaf(self):
        self.write("Native/Ipc/Frame.h", '#include <string>')
        self.write("Native/Cards/Renderer.cpp", '#include "../Ipc/Frame.h"')
        self.write("Native/Obj/Generated.cpp", '#include "../TrafficMonitor/Host.h"')
        self.assertEqual(({("cards", "ipc")}, ""), self.inspect())
        self.write("Native/Ipc/Frame.h", '#include "../TrafficMonitor/Missing.h"')
        self.assertIn("unresolved relative", self.inspect()[1])

    def test_source_links_cannot_bypass_project_references(self):
        self.write("UI/UI.csproj", r"""<Project><ItemGroup>
            <Compile Include="..\Contracts\*.cs" />
            <Compile Include="..\Media\**\*.cs" />
            <ProjectReference Include="../Media/Media.csproj"/>
            </ItemGroup></Project>""")
        edges, error = self.inspect()
        self.assertIn(("ui", "contracts"), edges)
        self.assertIn("forbidden Compile", error)
        self.assertIn("forbidden ProjectReference", error)


if __name__ == "__main__":
    unittest.main()
