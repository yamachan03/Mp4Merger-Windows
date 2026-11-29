using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using Mp4Merger.Core;

namespace Mp4Merger.Tests;

/// Verifies that Real-ESRGAN updates either land completely or leave the
/// previous install intact (staging, validation, Zip Slip guard, rollback).
public class DependencyExtractTests
{
    private static string CreateTempDir()
    {
        string path = Path.Combine(Path.GetTempPath(), "mp4m_dep_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static string CreateZip(string dir, string name, Dictionary<string, string> entries)
    {
        string zipPath = Path.Combine(dir, name);
        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (var pair in entries)
        {
            var entry = archive.CreateEntry(pair.Key);
            using var writer = new StreamWriter(entry.Open());
            writer.Write(pair.Value);
        }
        return zipPath;
    }

    [Fact]
    public void ExtractsFreshRealEsrganArchiveAndLeavesNoStagingTrash()
    {
        string work = CreateTempDir();
        try
        {
            string target = Path.Combine(work, "install");
            string zip = CreateZip(work, "ok.zip", new()
            {
                ["realesrgan-ncnn-vulkan.exe"] = "new-exe",
                ["vcomp140.dll"] = "new-dll",
                ["models/x4.bin"] = "new-model",
            });

            DependencyManager.ExtractRealEsrgan(zip, target, "en");

            Assert.Equal("new-exe", File.ReadAllText(Path.Combine(target, "realesrgan-ncnn-vulkan.exe")));
            Assert.Equal("new-dll", File.ReadAllText(Path.Combine(target, "vcomp140.dll")));
            Assert.Equal("new-model", File.ReadAllText(Path.Combine(target, "models", "x4.bin")));
            Assert.Empty(Directory.GetDirectories(target, ".realesrgan_*"));
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ReplacesExistingInstallAtomically()
    {
        string work = CreateTempDir();
        try
        {
            string target = Path.Combine(work, "install");
            Directory.CreateDirectory(Path.Combine(target, "models"));
            File.WriteAllText(Path.Combine(target, "realesrgan-ncnn-vulkan.exe"), "old-exe");
            File.WriteAllText(Path.Combine(target, "models", "obsolete.bin"), "old-model");

            string zip = CreateZip(work, "update.zip", new()
            {
                ["realesrgan-ncnn-vulkan.exe"] = "v2-exe",
                ["models/x4.bin"] = "v2-model",
            });

            DependencyManager.ExtractRealEsrgan(zip, target, "ja");

            Assert.Equal("v2-exe", File.ReadAllText(Path.Combine(target, "realesrgan-ncnn-vulkan.exe")));
            Assert.Equal("v2-model", File.ReadAllText(Path.Combine(target, "models", "x4.bin")));
            Assert.False(File.Exists(Path.Combine(target, "models", "obsolete.bin")));
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RejectsIncompleteArchiveWithoutTouchingExistingInstall()
    {
        string work = CreateTempDir();
        try
        {
            string target = Path.Combine(work, "install");
            Directory.CreateDirectory(Path.Combine(target, "models"));
            File.WriteAllText(Path.Combine(target, "realesrgan-ncnn-vulkan.exe"), "good-exe");
            File.WriteAllText(Path.Combine(target, "models", "good.bin"), "good-model");

            string brokenZip = CreateZip(work, "broken.zip", new()
            {
                ["realesrgan-ncnn-vulkan.exe"] = "half-exe",
                // models/ intentionally missing
            });

            Assert.Throws<InvalidOperationException>(() =>
                DependencyManager.ExtractRealEsrgan(brokenZip, target, "ja"));

            Assert.Equal("good-exe", File.ReadAllText(Path.Combine(target, "realesrgan-ncnn-vulkan.exe")));
            Assert.Equal("good-model", File.ReadAllText(Path.Combine(target, "models", "good.bin")));
            Assert.Empty(Directory.GetDirectories(target, ".realesrgan_stage_*"));
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    [Fact]
    public void IgnoresZipSlipEntries()
    {
        string work = CreateTempDir();
        try
        {
            string target = Path.Combine(work, "install");
            string zip = CreateZip(work, "slip.zip", new()
            {
                ["../escaped.txt"] = "evil",
                ["realesrgan-ncnn-vulkan.exe"] = "exe",
                ["models/x4.bin"] = "model",
            });

            DependencyManager.ExtractRealEsrgan(zip, target, "en");

            Assert.False(File.Exists(Path.Combine(work, "escaped.txt")));
            Assert.True(File.Exists(Path.Combine(target, "realesrgan-ncnn-vulkan.exe")));
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RollsBackEntireUpdateWhenModelsDirectoryIsLocked()
    {
        string work = CreateTempDir();
        try
        {
            string target = Path.Combine(work, "install");
            Directory.CreateDirectory(Path.Combine(target, "models"));
            File.WriteAllText(Path.Combine(target, "a_first.dll"), "old-dll");
            File.WriteAllText(Path.Combine(target, "realesrgan-ncnn-vulkan.exe"), "old-exe");
            string lockedModel = Path.Combine(target, "models", "locked.bin");
            File.WriteAllText(lockedModel, "old-model");

            string zip = CreateZip(work, "update.zip", new()
            {
                ["a_first.dll"] = "new-dll",
                ["realesrgan-ncnn-vulkan.exe"] = "new-exe",
                ["models/x4.bin"] = "new-model",
            });

            // Hold a file inside models\ open with FileShare.None so Directory.Move(models)
            // fails partway through the swap, after earlier files have already moved.
            using (var lockStream = new FileStream(lockedModel, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Throws<IOException>(() =>
                    DependencyManager.ExtractRealEsrgan(zip, target, "en"));
            }

            // Everything must be back to the original version.
            Assert.Equal("old-dll", File.ReadAllText(Path.Combine(target, "a_first.dll")));
            Assert.Equal("old-exe", File.ReadAllText(Path.Combine(target, "realesrgan-ncnn-vulkan.exe")));
            Assert.Equal("old-model", File.ReadAllText(lockedModel));
            Assert.Empty(Directory.GetDirectories(target, ".realesrgan_*"));
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }
}
