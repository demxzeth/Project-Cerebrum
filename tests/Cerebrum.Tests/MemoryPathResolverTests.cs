using Cerebrum.Core.Memory;
using Xunit;

namespace Cerebrum.Tests;

public sealed class MemoryPathResolverTests
{
    [Fact]
    public void ResolvePromptsPath_IsolatesPromptsJsonPerSaveSlot()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "CerebrumTests_Paths_" + Guid.NewGuid().ToString("N"));

        string saveAPrompts = MemoryPathResolver.ResolvePromptsPath(baseDir, "campaign_alpha");
        string saveBPrompts = MemoryPathResolver.ResolvePromptsPath(baseDir, "campaign_beta");
        string defaultPrompts = MemoryPathResolver.ResolvePromptsPath(baseDir, null);

        Assert.NotEqual(saveAPrompts, saveBPrompts);
        Assert.NotEqual(saveAPrompts, defaultPrompts);
        Assert.Equal(MemoryPathResolver.PromptsFileName, Path.GetFileName(saveAPrompts));
        Assert.Equal(MemoryPathResolver.PromptsFileName, Path.GetFileName(saveBPrompts));
        Assert.Equal(
            MemoryPathResolver.ResolveSaveDirectory(baseDir, "campaign_alpha"),
            Path.GetDirectoryName(saveAPrompts));
        Assert.Equal(
            MemoryPathResolver.ResolveSaveDirectory(baseDir, "campaign_beta"),
            Path.GetDirectoryName(saveBPrompts));
        Assert.Equal(
            Path.Combine(MemoryPathResolver.ResolveSaveDirectory(baseDir, "default"), "prompts.json"),
            defaultPrompts);
    }

    [Fact]
    public void ResolveSaveDirectory_PrefixesSaveFolderWithSaveUnderscore()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "CerebrumTests_Paths_" + Guid.NewGuid().ToString("N"));

        string alphaDir = MemoryPathResolver.ResolveSaveDirectory(baseDir, "campaign_alpha");
        string alreadyPrefixed = MemoryPathResolver.ResolveSaveDirectory(baseDir, "save_slot1");
        string defaultDir = MemoryPathResolver.ResolveSaveDirectory(baseDir, null);

        Assert.Equal("save_campaign_alpha", Path.GetFileName(alphaDir));
        Assert.Equal("save_slot1", Path.GetFileName(alreadyPrefixed));
        Assert.Equal("save_default", Path.GetFileName(defaultDir));
    }

    [Fact]
    public void ResolvePromptsPath_SanitizesTraversalAndReservedNames()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "CerebrumTests_Paths_" + Guid.NewGuid().ToString("N"));
        string savesRoot = Path.GetFullPath(Path.Combine(baseDir, MemoryPathResolver.SavesDirectoryName));

        string traversal = MemoryPathResolver.ResolvePromptsPath(baseDir, @"..\..\etc\passwd");
        Assert.StartsWith(savesRoot + Path.DirectorySeparatorChar, Path.GetFullPath(traversal), StringComparison.OrdinalIgnoreCase);

        string reserved = MemoryPathResolver.ResolvePromptsPath(baseDir, "CON");
        Assert.StartsWith(savesRoot + Path.DirectorySeparatorChar, Path.GetFullPath(reserved), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("slot_CON", reserved, StringComparison.OrdinalIgnoreCase);
    }
}
