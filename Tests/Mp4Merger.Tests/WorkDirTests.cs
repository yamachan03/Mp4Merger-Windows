using System;
using Mp4Merger.Core;

namespace Mp4Merger.Tests;

/// Which leftover folders in %TEMP% get cleared away.
///
/// Work folders carry the owning process ID so two running copies of the app
/// never clear each other's folder mid-merge. Folders from before that rule
/// (and from before the AI upscaler moved under the same name) carry no owner,
/// so age is the only safe signal -- an older copy of the app could still be
/// filling one.
public class WorkDirTests
{
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Ancient = TimeSpan.FromDays(200);

    private const int OwnPid = 4242;
    private const int DeadPid = 777;
    private const int LivePid = 888;

    private static bool IsAlive(int pid) => pid == LivePid || pid == OwnPid;

    private static bool Stale(string name, TimeSpan age, bool includingOwn = false)
        => WorkDir.IsStale(name, OwnPid, includingOwn, age, IsAlive);

    [Fact]
    public void OwnerIsReadBackFromTheName()
    {
        string name = WorkDir.NameFor(12345);
        Assert.Equal(12345, WorkDir.OwnerOf(name));
    }

    [Fact]
    public void AnotherLiveProcessFolderIsKept()
        => Assert.False(Stale(WorkDir.NameFor(LivePid), Fresh));

    [Fact]
    public void AFolderOfAProcessThatDiedIsRemoved()
        => Assert.True(Stale(WorkDir.NameFor(DeadPid), Fresh));

    [Fact]
    public void OurOwnFolderGoesOnlyAtQuit()
    {
        string own = WorkDir.NameFor(OwnPid);
        Assert.False(Stale(own, Fresh, includingOwn: false));
        Assert.True(Stale(own, Fresh, includingOwn: true));
    }

    [Fact]
    public void SomebodyElsesTempFolderIsNeverTouched()
    {
        Assert.False(Stale("Temp1234", Ancient));
        Assert.False(Stale("Mp4Splitter-pid1-abc", Ancient));
        Assert.False(WorkDir.IsOurs("NotMp4Merger-pid1"));
    }

    // Folders the AI upscaler made under the old name. The cleanup scan only
    // looked for "Mp4Merger-", so these stayed in %TEMP% for good: two from
    // March and May 2026 were still sitting there on 2026-11-29.
    [Fact]
    public void TheOldUpscalerNameIsRecognisedAsOurs()
        => Assert.True(WorkDir.IsOurs("Mp4Merger_Upscale_0131fa7a-f0ff-49fa-999b-bee8e18de50b"));

    [Fact]
    public void AnOldUpscalerFolderGoesOnceItIsADayOld()
        => Assert.True(Stale("Mp4Merger_Upscale_0131fa7a-f0ff-49fa-999b-bee8e18de50b", Ancient));

    // It records no owner, so a copy of the app that is using it right now
    // would look exactly the same. Age is the only thing keeping it safe.
    [Fact]
    public void AFreshOldNameFolderIsLeftAlone()
        => Assert.False(Stale("Mp4Merger_Upscale_0131fa7a-f0ff-49fa-999b-bee8e18de50b", Fresh));

    [Fact]
    public void AFolderWithNoOwnerRecordedFollowsTheSameAgeRule()
    {
        Assert.False(Stale("Mp4Merger-abc123", Fresh));
        Assert.True(Stale("Mp4Merger-abc123", Ancient));
    }
}
