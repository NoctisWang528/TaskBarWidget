#include "../Builtins/PluginIniOptions.h"
#include "BuiltinIniOptionsTests.h"
#include <cassert>
#include <iostream>

static void TestIniLineBoundaries()
{
    using namespace PluginIniOptions;
    ValueToken value;
    BooleanToken boolean;
    // The legacy string reader accepts a header suffix and treats comments as
    // data. The boolean reader requires a valid header and an isolated token.
    std::string loose = "[ Config ] unexpected\r\nx= 1 ; text\r\n";
    assert(FindValue(loose, "config", "X", value) && value.value == "1 ; text");
    assert(!FindBoolean(loose, "config", "x", boolean));
    assert(SetValue(loose, "config", "x", "no"));
    assert(loose == "[ Config ] unexpected\r\nx= no\r\n");

    std::string mixed = "\xef\xbb\xbf[Config] # note\r\n# header\n[config]\n  X = false\t; keep";
    assert(EnsureValue(mixed, "config", "key", "added"));
    assert(mixed == "\xef\xbb\xbf[Config] # note\r\nkey=added\r\n# header\n[config]\n  X = false\t; keep");
    assert(SetBoolean(mixed, "config", "x", true));
    assert(mixed.ends_with("  X = true\t; keep"));
    assert(DeleteValue(mixed, "config", "x"));
    assert(mixed.ends_with("[config]\n"));

    std::string finalHeader = "[other]\ny=42\n[config]";
    assert(EnsureValue(finalHeader, "config", "x", ""));
    assert(SetValue(finalHeader, "config", "x", "42"));
    assert(finalHeader == "[other]\ny=42\n[config]\nx=42\n");
    for (const auto& invalid : { std::string("[config]\nx=1\n[CONFIG]\nX=2"),
        std::string("[config]\nx=1") + '\0' + "tail" })
    {
        auto copy = invalid;
        assert(!EnsureValue(copy, "config", "x", "0"));
        assert(!SetValue(copy, "config", "x", "0"));
        assert(!SetBoolean(copy, "config", "x", false));
        assert(!DeleteValue(copy, "config", "x"));
        assert(copy == invalid);
    }
}

int main()
{
    TestIniLineBoundaries();
    TestBuiltinIniOptions();
    using namespace PluginIniOptions;
    // Synthetic credentials only; the test never reads installed plugin files.
    std::string bytes = "\xef\xbb\xbf[config]\r\nshow_weather_icon = true ; retain comment\r\ncity_name = \xe5\x8f\xb0\xe5\x8c\x97\r\n[hfw]\r\nAppKey = synthetic-test-only\r\nshow_rt_wind = false\r\n";
    const auto original = bytes;
    BooleanToken token;
    assert(FindBoolean(bytes, "config", "show_weather_icon", token) && token.value && !token.numeric);
    assert(SetBoolean(bytes, "config", "show_weather_icon", false));
    auto expected = original; expected.replace(expected.find("true"), 4, "false");
    assert(bytes == expected); // BOM, UTF-8 city, credential, comments and CRLF preserved byte for byte.
    assert(SetBoolean(bytes, "hfw", "show_rt_wind", true));
    assert(bytes.find("AppKey = synthetic-test-only\r\n") != std::string::npos);
    std::string numeric = "[config]\nshow_percent=0\nunknown = 42";
    assert(SetBoolean(numeric, "config", "show_percent", true));
    assert(numeric == "[config]\nshow_percent=1\nunknown = 42");
    std::string duplicate = "[config]\nshow_percent=0\nshow_percent=1\n";
    assert(!SetBoolean(duplicate, "config", "show_percent", true));
    assert(duplicate == "[config]\nshow_percent=0\nshow_percent=1\n");
    std::string mixedCaseDuplicate = "[config]\nshow_percent=0\nSHOW_PERCENT=1\n";
    assert(!SetBoolean(mixedCaseDuplicate, "config", "show_percent", true));
    for (const auto* invalid : {"yes", "true extra", "true;comment\nshow_percent=0"})
    {
        std::string unsupported = std::string("[config]\nshow_percent=") + invalid;
        assert(!SetBoolean(unsupported, "config", "show_percent", true));
    }
    std::string unrelated = "[other]\nshow_percent=1\n";
    assert(!SetBoolean(unrelated, "config", "show_percent", true));
    unrelated = "[config]\n[other] ; section comment\nshow_percent=1\n";
    assert(!SetBoolean(unrelated, "config", "show_percent", true));
    unrelated = "[config]\n[malformed\nshow_percent=1\n";
    assert(!SetBoolean(unrelated, "config", "show_percent", true));
    std::string utf16("\xff\xfe[\0c\0o\0n\0f\0i\0g\0]\0", 18);
    assert(!FindBoolean(utf16, "config", "show_percent", token));
    std::string migration = "\xef\xbb\xbf[config]\r\nshow_weather_icon=1\r\nshow_weather_in_tooltips=1\r\ncity_name=Beijing\r\n";
    assert(DeleteValue(migration, "config", "show_weather_in_tooltips"));
    assert(migration == "\xef\xbb\xbf[config]\r\nshow_weather_icon=1\r\ncity_name=Beijing\r\n");
    assert(!DeleteValue(migration, "config", "show_weather_in_tooltips"));
    assert(migration == "\xef\xbb\xbf[config]\r\nshow_weather_icon=1\r\ncity_name=Beijing\r\n");
    std::string duplicateTooltip = "[config]\r\nshow_weather_in_tooltips=0\r\nshow_weather_in_tooltips=1\r\n";
    assert(!DeleteValue(duplicateTooltip, "config", "show_weather_in_tooltips"));
    assert(duplicateTooltip.find("show_weather_in_tooltips=0") != std::string::npos && duplicateTooltip.find("show_weather_in_tooltips=1") != std::string::npos);
    std::cout << "Plugin INI allowlist token and byte-preservation tests passed.\n";
}
