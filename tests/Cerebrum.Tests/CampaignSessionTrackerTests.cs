using Cerebrum.Core.Memory;
using Xunit;

namespace Cerebrum.Tests;

public sealed class CampaignSessionTrackerTests : IDisposable
{
    private readonly string _tempSavesRoot;

    public CampaignSessionTrackerTests()
    {
        _tempSavesRoot = Path.Combine(
            Path.GetTempPath(),
            "CerebrumTests",
            $"CampaignTracker_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempSavesRoot);
    }

    [Fact]
    public void CreateNewCampaign_GeneratesDistinctCampaignDirectories()
    {
        var tracker = new CampaignSessionTracker(_tempSavesRoot);
        var fixedTime = new DateTimeOffset(2026, 12, 16, 2, 30, 0, TimeSpan.Zero);

        string first = tracker.CreateNewCampaign(fixedTime);
        Directory.CreateDirectory(Path.Combine(_tempSavesRoot, first));
        tracker.BindSlotToCampaign("Slot1", first);

        string second = tracker.CreateNewCampaign(fixedTime);
        Assert.NotEqual(first, second);
        Assert.True(CampaignSessionTracker.IsCanonicalCampaignId(first));
        Assert.True(CampaignSessionTracker.IsCanonicalCampaignId(second));
    }

    [Fact]
    public void BindSlotToCampaign_PersistsAcrossReload_AndIsolatesOtherSlots()
    {
        var tracker = new CampaignSessionTracker(_tempSavesRoot);
        string campaignA = tracker.CreateNewCampaign(new DateTimeOffset(2026, 12, 16, 1, 0, 0, TimeSpan.Zero));
        string campaignB = tracker.CreateNewCampaign(new DateTimeOffset(2026, 12, 16, 2, 0, 0, TimeSpan.Zero));

        tracker.BindSlotToCampaign("AutoSave", campaignA);
        tracker.BindSlotToCampaign("ManualSave2", campaignB);

        // Reload from disk.
        var reloaded = new CampaignSessionTracker(_tempSavesRoot);
        Assert.Equal(campaignA, reloaded.ResolveCampaignForSlot("AutoSave"));
        Assert.Equal(campaignB, reloaded.ResolveCampaignForSlot("ManualSave2"));
        string legacyResolved = reloaded.ResolveCampaignForSlot("LegacySave");
        Assert.True(CampaignSessionTracker.IsCanonicalCampaignId(legacyResolved));
        Assert.NotEqual(campaignA, legacyResolved);
        Assert.NotEqual(campaignB, legacyResolved);
    }

    [Fact]
    public void ResolveForLoadedSlot_ContinueWithoutSlotName_PreservesLastActiveCampaign()
    {
        var tracker = new CampaignSessionTracker(_tempSavesRoot);
        string campaign = tracker.CreateNewCampaign(new DateTimeOffset(2026, 12, 16, 10, 45, 36, TimeSpan.Zero));
        tracker.BindSlotToCampaign("Quicksave", campaign);

        var reloaded = new CampaignSessionTracker(_tempSavesRoot);
        Assert.Equal(campaign, reloaded.ResolveForLoadedSlot(null, @"C:\Users\u\AppData\Local\Medieval_Dynasty\Saved\SaveGames\Quicksave.sav"));
        Assert.Equal(campaign, reloaded.ResolveForLoadedSlot("default", null));
    }

    [Fact]
    public void ResolveForLoadedSlot_DoesNotGlueQuickOrAutoSaveToPlaceholderSave()
    {
        File.WriteAllText(
            Path.Combine(_tempSavesRoot, CampaignSessionTracker.IndexFileName),
            """{"LastActiveCampaignId":"Save","SlotToCampaign":{"Save":"Save"}}""");

        var tracker = new CampaignSessionTracker(_tempSavesRoot);
        string resolvedQuick = tracker.ResolveForLoadedSlot("Quicksave_Label", @"C:\Saves\Quicksave.sav", worldFingerprint: "fp_oxbow_y2");
        Assert.NotEqual("Save", resolvedQuick);
        Assert.True(CampaignSessionTracker.IsCanonicalCampaignId(resolvedQuick));

        string resolvedByFp = tracker.ResolveForLoadedSlot("Save", null, worldFingerprint: "fp_oxbow_y2");
        Assert.Equal(resolvedQuick, resolvedByFp);

        string otherWorld = tracker.ResolveForLoadedSlot("Save", @"C:\Saves\Manual_2.sav", worldFingerprint: "fp_valley_y1");
        Assert.True(CampaignSessionTracker.IsCanonicalCampaignId(otherWorld));
        Assert.NotEqual(resolvedQuick, otherWorld);
    }

    [Fact]
    public void ResolveForLoadedSlot_IsolatesQuickSaveWhenWorldFingerprintDiffers()
    {
        var tracker = new CampaignSessionTracker(_tempSavesRoot);
        string first = tracker.ResolveForLoadedSlot("Quicksave_Label", @"C:\Saves\Quicksave.sav", worldFingerprint: "oxbow_pop135_rep2400");
        string second = tracker.ResolveForLoadedSlot("Quicksave_Label", @"C:\Saves\Quicksave.sav", worldFingerprint: "valley_pop12_rep150");

        Assert.NotEqual(first, second);
        Assert.Matches(@"^save_[0-9a-f]{8}$", second);

        var reloaded = new CampaignSessionTracker(_tempSavesRoot);
        Assert.Equal(first, reloaded.ResolveForLoadedSlot("Quicksave_Label", @"C:\Saves\Quicksave.sav", worldFingerprint: "oxbow_pop135_rep2400"));
        Assert.Equal(second, reloaded.ResolveForLoadedSlot("Quicksave_Label", @"C:\Saves\Quicksave.sav", worldFingerprint: "valley_pop12_rep150"));
    }

    [Fact]
    public void LoadIndex_FiltersGarbageNonCanonicalEntriesWithoutDossiers()
    {
        File.WriteAllText(
            Path.Combine(_tempSavesRoot, CampaignSessionTracker.IndexFileName),
            """
            {
              "LastActiveCampaignId": "Autosave1_Label_Valley_pop_1",
              "LastActiveWorldFingerprint": "Valley|pop:1|rep:0|bld:0",
              "SlotToCampaign": {
                "Save": "Save",
                "Quicksave_Label": "Quicksave_Label",
                "fp:Valley|pop:1|rep:0|bld:0": "save_11223344",
                "GoodSlot": "save_aabbccdd"
              },
              "CampaignFingerprints": {
                "save_11223344": "Valley|pop:1|rep:0|bld:0",
                "save_aabbccdd": "Oxbow|pop:135|rep:5000|bld:157"
              }
            }
            """);

        var tracker = new CampaignSessionTracker(_tempSavesRoot);
        Assert.Null(tracker.LastActiveCampaignId);
        Assert.Equal("save_aabbccdd", tracker.ResolveCampaignForSlot("GoodSlot"));
        Assert.True(CampaignSessionTracker.IsPlaceholderFingerprint("Valley|pop:1|rep:0|bld:0"));
        Assert.False(CampaignSessionTracker.IsPlaceholderFingerprint("Oxbow|pop:135|rep:5000|bld:157"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempSavesRoot))
            {
                Directory.Delete(_tempSavesRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup failures.
        }
    }
}
