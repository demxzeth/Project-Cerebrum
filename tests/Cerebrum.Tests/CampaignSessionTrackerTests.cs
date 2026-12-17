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
        Assert.StartsWith("campaign_20261216_023000", first);
        Assert.StartsWith("campaign_20261216_023000", second);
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
        Assert.Equal("LegacySave", reloaded.ResolveCampaignForSlot("LegacySave"));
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
