using System;
using System.IO;
using Mp4Merger.Core;

namespace Mp4Merger.Tests;

/// Which leftover folders in %TEMP% get cleared away.
///
/// Work folders carry the owning process ID so two running copies of the app
/// never clear each other's folder mid-merge. The AI upscaler's older folders
/// carry no owner, so there is nothing to tell a dead leftover from one being
/// filled right now -- those are only ever removed when empty.
public class WorkDirTests
{
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Ancient = TimeSpan.FromDays(200);

    private const int OwnPid = 4242;
    private const int DeadPid = 777;
    private const int LivePid = 888;

    private const string Legacy = "Mp4Merger_Upscale_0131fa7a-f0ff-49fa-999b-bee8e18de50b";

    private static bool IsAlive(int pid) => pid == LivePid || pid == OwnPid;

    private static bool Stale(string name, TimeSpan age, bool includingOwn = false, bool empty = true)
        => WorkDir.IsStale(name, OwnPid, includingOwn, age, IsAlive, () => empty);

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

    [Fact]
    public void AFolderWithNoOwnerRecordedFollowsTheAgeRule()
    {
        Assert.False(Stale("Mp4Merger-abc123", Fresh));
        Assert.True(Stale("Mp4Merger-abc123", Ancient));
    }

    // --- the old upscaler folders ------------------------------------------

    [Fact]
    public void TheOldUpscalerNameIsRecognisedAsOurs()
    {
        Assert.True(WorkDir.IsOurs(Legacy));
        Assert.True(WorkDir.IsLegacy(Legacy));
        Assert.False(WorkDir.IsLegacy(WorkDir.NameFor(1)));
    }

    [Fact]
    public void AnEmptyOldFolderGoesOnceItIsADayOld()
        => Assert.True(Stale(Legacy, Ancient, empty: true));

    [Fact]
    public void AFreshOldFolderIsLeftAlone()
        => Assert.False(Stale(Legacy, Fresh, empty: true));

    // The frames go into `frames\` *beneath* the folder and Windows leaves the
    // parent's write time alone when a child grows, so a 30-hour upscale run by
    // an older copy of the app reads as "a day old" while it is still going.
    // Emptiness is what keeps those hours of PNGs from being deleted.
    [Fact]
    public void AnOldFolderWithSomethingInItIsNeverRemoved()
    {
        Assert.False(Stale(Legacy, Ancient, empty: false));
        Assert.False(Stale(Legacy, Fresh, empty: false));
    }

    // --- the scan itself ---------------------------------------------------

    // This is where the fault actually was: the scan asked only for
    // `Mp4Merger-*`, so no rule above ever saw an old upscaler folder.
    [Fact]
    public void TheScanLooksForTheOldNamesToo()
    {
        Assert.Contains("Mp4Merger-*", WorkDir.ScanPatterns());
        Assert.Contains("Mp4Merger_Upscale_*", WorkDir.ScanPatterns());
    }

    [Fact]
    public void RemoveStaleClearsAnOldEmptyFolderAndSparesOneInUse()
    {
        string temp = Path.GetTempPath();
        string marker = Guid.NewGuid().ToString("N");

        string emptyOld = Path.Combine(temp, "Mp4Merger_Upscale_" + marker + "-empty");
        string busyOld = Path.Combine(temp, "Mp4Merger_Upscale_" + marker + "-busy");
        string ours = Path.Combine(temp, WorkDir.NameFor(Environment.ProcessId));

        try
        {
            Directory.CreateDirectory(emptyOld);
            Directory.SetLastWriteTime(emptyOld, DateTime.Now.AddDays(-365));

            Directory.CreateDirectory(Path.Combine(busyOld, "frames"));
            File.WriteAllText(Path.Combine(busyOld, "frames", "frame_000001.png"), "x");
            Directory.SetLastWriteTime(busyOld, DateTime.Now.AddDays(-365));

            Directory.CreateDirectory(ours);

            WorkDir.RemoveStale(includingOwn: false);

            Assert.False(Directory.Exists(emptyOld));   // old and empty -> goes
            Assert.True(Directory.Exists(busyOld));     // holds frames -> stays
            Assert.True(Directory.Exists(ours));        // this process is alive
        }
        finally
        {
            foreach (string path in new[] { emptyOld, busyOld, ours })
            {
                try { Directory.Delete(path, recursive: true); } catch { }
            }
        }
    }
}
