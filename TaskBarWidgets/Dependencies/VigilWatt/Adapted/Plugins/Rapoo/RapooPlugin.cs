using TaskBarWidgets.PeripheralHost;
using VigilWatt.Core.Hid;
using VigilWatt.Core.Models;

namespace VigilWatt.Core.Plugins.Rapoo;

// TaskBarWidgets adaptation of the MIT VigilWatt Rapoo plugin. The host owns
// the lifetime of each request. No persistent listener, write or settings I/O.
public sealed class RapooPlugin : BatteryPluginBase
{
    public const ushort RapooVid = 0x24AE;
    public override string Name => "Rapoo";
    public override string DisplayName => "雷柏";
    public override string DisplayNameEn => "RAPOO";
    public override DeviceKind Kind => DeviceKind.Unknown;
    protected override bool WritesEnabled => false;
    protected override bool ProbeWrites => false;
    protected override HidDeviceHandle OpenDevice(HidDeviceInfo info) => info.OpenRead();
    protected override bool IsCandidate(HidDeviceInfo info) => RapooReports.Match(info) is not null;

    protected override string BuildDisplayName(HidDeviceInfo info) =>
        RapooReports.Match(info) is { Model.Length: > 0 } profile
            ? $"Rapoo {profile.Model}" : RapooCodec.DisplayName(info.Product, false, info.VidPid);

    protected override DeviceKind ResolveKind(string protocol) =>
        protocol is "status-report7" or "telink-8273" ? DeviceKind.Mouse : DeviceKind.Keyboard;

    protected override (string Protocol, int? Percent, ChargingState Charging)? Probe(HidDeviceHandle handle)
        => ProbeAsync(handle).GetAwaiter().GetResult();

    protected override async Task<(string Protocol, int? Percent, ChargingState Charging)?> ProbeAsync(HidDeviceHandle handle)
    {
        var profile = RapooReports.Match(handle.Info);
        if (profile is null) return null;
        int? chargingCandidate = null;
        long deadline = Environment.TickCount64 + 5000;
        // Some receivers emit unrelated high-rate traffic. Bound work as well as time.
        for (int frames = 0; frames < 128; frames++)
        {
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) break;
            var report = await handle.ReadInputAsync(TimeSpan.FromMilliseconds(remaining)).ConfigureAwait(false);
            if (report is null) break;
            if (RapooReports.Decode(handle.Info, report) is not { } value) continue;
            // VT firmware briefly reports charging on a link change. Require
            // a second status without opening another handle or adding a timer.
            if (profile.Format == RapooReports.Frame.Vt && value.Charging == ChargingState.Charging &&
                chargingCandidate is null)
            {
                chargingCandidate = value.Percent;
                continue;
            }
            return (profile.Protocol, value.Percent, value.Charging);
        }
        return chargingCandidate.HasValue ? (profile.Protocol, chargingCandidate, ChargingState.Unknown) : null;
    }

    protected override (int? Percent, ChargingState Charging)? PollDevice(TrackedDevice _) => null;
}
