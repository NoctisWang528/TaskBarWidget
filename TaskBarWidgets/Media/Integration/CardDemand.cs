using TaskbarLyrics.App;

namespace TaskBarWidgets.Media.Integration;

// The legacy "subscribeCardLyrics" message opens the whole group. Only the
// enabled media card (or an independent UI subscriber) needs presentation ticks.
internal readonly struct CardDemand(AppSettings settings, bool groupVisible)
{
    private bool Enabled(string id) => settings.QuickCardEnabled.GetValueOrDefault(id);
    private bool Warm => settings.QuickCardResourceMode == QuickCardResourceMode.Resident;
    public bool Refresh(string id) => (groupVisible || Warm) && Enabled(id);
    public bool PresentMedia => groupVisible && Enabled("media");
    public bool KeepMediaWarm => !groupVisible && Warm && Enabled("media");
    public bool NeedsFrames(bool uiSubscribed) => PresentMedia || uiSubscribed;
    // Updates, peripherals and AI publish their own changes. Their presence
    // alone must never keep the general 400 ms refresh timer running.
    public bool NeedsTimer => PresentMedia || Refresh("device") || Refresh("traffic") || Refresh("weather");
}
