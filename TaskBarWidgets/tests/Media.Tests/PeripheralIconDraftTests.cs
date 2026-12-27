using System.Text.Json.Nodes;
using TaskBarWidgets.UI.Settings;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class PeripheralIconDraftTests
{
    private const string Old = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Other = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string Retained = "cccccccccccccccccccccccccccccccc";

    private static JsonObject Settings(JsonObject? icons = null)
    {
        var values = new JsonObject { ["mode"] = "compact", ["order"] = new JsonArray(Old, Other) };
        if (icons is not null) values["iconOverrides"] = icons;
        return new JsonObject { ["peripheralBattery"] = values };
    }

    private static JsonObject Aliases() => new()
    {
        ["version"] = 2,
        ["aliases"] = new JsonObject { [Old] = Retained, [Other] = Retained }
    };

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData(null, false)]
    public void LegacyAutomaticSurvivesRevertDuringSaveAndReopen(string? automatic, bool hasSection)
    {
        var legacy = hasSection ? Settings() : new JsonObject();
        var draft = new SettingsDraft();
        draft.Readback(legacy);
        var devices = new PeripheralSettingsDraft(draft);
        Assert.Null(devices.Icon(Old));
        devices.SetIcon(Old, "mouse");
        var first = draft.Capture();
        devices.SetIcon(Old, automatic);
        Assert.Empty(draft.Pending);
        Assert.False(devices.Values.ContainsKey("iconOverrides"));

        draft.Readback(first.Values, first);
        Assert.Null(devices.Icon(Old));
        Assert.Equal("mouse", draft.GetSaved("peripheralBattery")!["iconOverrides"]![Old]!.GetValue<string>());
        var clear = draft.Capture();
        Assert.Empty(clear.Values["peripheralBattery"]!["iconOverrides"]!.AsObject());
        Assert.False(clear.Values["peripheralBattery"]!.AsObject().ContainsKey("cardVisibility"));
        draft.Readback(clear.Values, clear);
        Assert.Empty(draft.Pending);

        var reopened = new SettingsDraft();
        reopened.Readback(clear.Values);
        Assert.Null(new PeripheralSettingsDraft(reopened).Icon(Old));
        reopened.Readback(JsonNode.Parse(legacy.ToJsonString())!.AsObject());
        Assert.Null(legacy["peripheralBattery"]?["iconOverrides"]);
        Assert.Null(new PeripheralSettingsDraft(reopened).Icon(Old));
        Assert.Empty(reopened.Pending);
    }

    [Fact]
    public void IconLimitAndSnapshotIsolationAlsoApplyToPendingChanges()
    {
        var icons = new JsonObject();
        for (var i = 0; i < 257; i++) icons[i.ToString("x32")] = "pen";
        var draft = new SettingsDraft();
        draft.Readback(Settings(icons));
        var devices = new PeripheralSettingsDraft(draft);
        var id = new string('0', 32);
        devices.SetIcon(id, "tablet");
        devices.Values["iconOverrides"]![id] = "keyboard";
        Assert.Equal("tablet", devices.Icon(id));
        Assert.Equal(256, draft.Capture().Values["peripheralBattery"]!["iconOverrides"]!.AsObject().Count);
    }

    [Fact]
    public void InvalidChoicesAndControlRefreshCannotOverwriteSavedIcons()
    {
        var draft = new SettingsDraft();
        draft.Readback(Settings(new JsonObject
        {
            [Old] = "keyboard", [Other] = "unknown", [Retained] = 42, ["bad"] = "mouse"
        }));
        var devices = new PeripheralSettingsDraft(draft);
        devices.SetIcon("bad", "watch");
        devices.SetIcon(Old, "unknown");
        devices.SetIcon(Old, " ");
        devices.SetIcon(Other, "Mouse");
        draft.UpdatingControls = true;
        devices.SetIcon(Old, null);
        devices.SetVisible(Other, true);
        draft.UpdatingControls = false;
        Assert.Empty(draft.Pending);
        devices.Set("mode", "detailed");
        Assert.Equal("keyboard", devices.Icon(Old));
        Assert.Null(devices.Icon(Other));
        Assert.False(devices.Visible(Other, false));
        Assert.Single(draft.Capture().Values["peripheralBattery"]!["iconOverrides"]!.AsObject());
    }

    [Theory]
    [InlineData(true, "watch")]
    [InlineData(false, "mouse")]
    public void SavedAliasesPreferExplicitRetainedIconThenLowestOldId(bool explicitChoice, string expected)
    {
        var icons = new JsonObject { [Other] = "keyboard", [Old] = "mouse" };
        if (explicitChoice) icons[Retained] = "watch";
        var draft = new SettingsDraft();
        draft.Readback(Settings(icons));
        draft.SetPeripheralAliases(Aliases());
        var devices = new PeripheralSettingsDraft(draft);
        Assert.Equal(expected, devices.Icon(Other));
        Assert.Equal(expected, devices.Icon(Retained));
        Assert.Single(devices.Values["iconOverrides"]!.AsObject());
        Assert.Empty(draft.Pending);
    }

    [Fact]
    public void MigrationKeepsSubmittedVisibilityAndNewerClearAcrossLegacyAcknowledgement()
    {
        var settings = Settings(new JsonObject { [Old] = "mouse", [Retained] = "watch" });
        settings["peripheralBattery"]!["cardVisibility"] = new JsonObject { [Old] = true, [Retained] = true };
        var draft = new SettingsDraft();
        draft.Readback(settings);
        var devices = new PeripheralSettingsDraft(draft);
        devices.SetVisible(Old, false);
        devices.SetIcon(Old, "speaker");
        var submitted = draft.Capture();
        devices.SetIcon(Old, null);
        draft.SetPeripheralAliases(Aliases());
        draft.Readback(submitted.Values, submitted);
        Assert.Null(devices.Icon(Retained));
        Assert.False(devices.Visible(Retained, true));
        Assert.Equal(new[] { Retained }, devices.Order([]));
        var retry = draft.Capture();
        Assert.Empty(retry.Values["peripheralBattery"]!["iconOverrides"]!.AsObject());
        draft.Readback(retry.Values, retry);
        Assert.Empty(draft.Pending);
        devices.SetIcon(Other, "earbuds");
        Assert.Equal("earbuds", devices.Icon(Old));
        Assert.False(devices.Visible(Other, true));
        Assert.Single(devices.Values["iconOverrides"]!.AsObject());
    }

    [Fact]
    public void ClearOnRetainedIdBeatsLegacyFallbackEvenWhenSaveRepliesArriveBackwards()
    {
        var draft = new SettingsDraft();
        draft.Readback(Settings(new JsonObject { [Old] = "mouse", [Retained] = "watch" }));
        var devices = new PeripheralSettingsDraft(draft);
        devices.SetIcon(Retained, null);
        var beforeMerge = draft.Capture();
        draft.SetPeripheralAliases(Aliases());
        var afterMerge = draft.Capture();
        Assert.Empty(afterMerge.Values["peripheralBattery"]!["iconOverrides"]!.AsObject());
        draft.Readback(afterMerge.Values, afterMerge);
        draft.Readback(beforeMerge.Values, beforeMerge);
        Assert.Null(devices.Icon(Old));
        Assert.Empty(draft.GetSaved("peripheralBattery")!["iconOverrides"]!.AsObject());
        Assert.Empty(draft.Pending);
    }

    [Fact]
    public void ServerMergingBeforeTheAliasSnapshotCannotUndoAutomaticMode()
    {
        var draft = new SettingsDraft();
        draft.Readback(Settings(new JsonObject { [Old] = "mouse", [Retained] = "watch" }));
        var devices = new PeripheralSettingsDraft(draft);
        devices.SetIcon(Retained, null);
        var beforeMerge = draft.Capture();
        // Media has resolved Old -> Retained but WinUI has not received this alias yet.
        draft.Readback(Settings(new JsonObject { [Retained] = "mouse" }), beforeMerge);
        draft.SetPeripheralAliases(Aliases());
        Assert.Null(devices.Icon(Retained));
        var merged = draft.Capture();
        Assert.Empty(merged.Values["peripheralBattery"]!["iconOverrides"]!.AsObject());
        draft.Readback(merged.Values, merged);
        Assert.Empty(draft.Pending);
        var reopened = new SettingsDraft();
        reopened.Readback(new JsonObject { ["peripheralBattery"] = draft.GetSaved("peripheralBattery") });
        Assert.Null(new PeripheralSettingsDraft(reopened).Icon(Retained));
    }

    [Fact]
    public void RevertedLegacyIconStillWinsWhenIdentitiesMergeDuringSave()
    {
        var draft = new SettingsDraft();
        draft.Readback(Settings(new JsonObject { [Old] = "mouse", [Retained] = "watch" }));
        var devices = new PeripheralSettingsDraft(draft);
        devices.SetIcon(Old, "pen");
        var submitted = draft.Capture();
        devices.SetIcon(Old, "mouse");
        Assert.Empty(draft.Pending);
        draft.SetPeripheralAliases(Aliases());
        draft.Readback(submitted.Values, submitted);
        Assert.Equal("mouse", devices.Icon(Retained));
        Assert.Single(draft.Pending);
        var retry = draft.Capture();
        draft.Readback(submitted.Values, retry, preservePending: true);
        Assert.Equal("mouse", devices.Icon(Other));
        Assert.Single(draft.Pending);
    }

    [Fact]
    public void OverlappingSavesReplayOnlyNewerEditsOnConfirmedDeviceValues()
    {
        var draft = new SettingsDraft();
        draft.Readback(Settings(new JsonObject { [Old] = "mouse", [Other] = "watch" }));
        var devices = new PeripheralSettingsDraft(draft);
        devices.SetIcon(Old, "pen");
        var first = draft.Capture();
        devices.SetIcon(Old, "mouse");
        devices.SetVisible(Old, false);
        var second = draft.Capture();
        devices.SetIcon(Other, null);

        var confirmed = Settings(new JsonObject { [Old] = "pen", [Other] = "watch", [Retained] = "tablet" });
        confirmed["peripheralBattery"]!["cardVisibility"] = new JsonObject { [Retained] = true };
        draft.Readback(confirmed, first);
        Assert.Equal("mouse", devices.Icon(Old));
        Assert.False(devices.Visible(Old, true));
        Assert.Equal("tablet", devices.Icon(Retained));
        Assert.True(devices.Visible(Retained, false));
        Assert.Null(devices.Icon(Other));

        draft.Readback(second.Values, second);
        Assert.Null(devices.Icon(Other));
        Assert.Equal("mouse", devices.Icon(Old));
        Assert.False(devices.Visible(Old, true));
        var last = draft.Capture();
        Assert.Single(last.Values["peripheralBattery"]!["iconOverrides"]!.AsObject());
        draft.Readback(last.Values, last);
        Assert.Empty(draft.Pending);
    }
}
