using System.Text.Json;
using EasyCopier.Shared.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EasyCopier.Tests.Shared.Configuration;

public sealed class SettingsServiceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"EasyCopierTests_{Guid.NewGuid():N}");

    [Fact]
    public async Task SaveAndLoadSettings_RoundTripsValues()
    {
        string settingsPath = Path.Combine(_tempDir, "appsettings.json");
        using var service = new SettingsService(NullLogger<SettingsService>.Instance, settingsPath);

        var settings = new AppSettings
        {
            PriceTier1 = 150,
            PriceTier4 = 550,
            GameSourceFolders = [@"D:\Games"]
        };

        await service.SaveSettingsAsync(settings);

        using var freshReader = new SettingsService(NullLogger<SettingsService>.Instance, settingsPath);
        AppSettings loaded = await freshReader.LoadSettingsAsync();

        Assert.Equal(150, loaded.PriceTier1);
        Assert.Equal(550, loaded.PriceTier4);
        Assert.Equal([@"D:\Games"], loaded.GameSourceFolders);
    }

    [Fact]
    public async Task SaveSettingsAsync_CreatesBackupAndWritesAtomicallyWithoutLeavingTempFiles()
    {
        string settingsPath = Path.Combine(_tempDir, "appsettings.json");
        string backupPath = settingsPath + ".bak";
        using var service = new SettingsService(NullLogger<SettingsService>.Instance, settingsPath);

        await service.SaveSettingsAsync(new AppSettings { PriceTier1 = 111 });
        Assert.True(File.Exists(settingsPath));
        Assert.False(File.Exists(backupPath));

        await service.SaveSettingsAsync(new AppSettings { PriceTier1 = 222 });
        Assert.True(File.Exists(backupPath));

        AppSettings? backup = JsonSerializer.Deserialize<AppSettings>(await File.ReadAllTextAsync(backupPath));
        AppSettings? primary = JsonSerializer.Deserialize<AppSettings>(await File.ReadAllTextAsync(settingsPath));
        Assert.NotNull(backup);
        Assert.NotNull(primary);
        Assert.Equal(111, backup!.PriceTier1);
        Assert.Equal(222, primary!.PriceTier1);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
    }

    [Fact]
    public async Task LoadSettingsAsync_WhenPrimaryCorrupt_RestoresFromBackupWithoutOverwritingCorruptFile()
    {
        string settingsPath = Path.Combine(_tempDir, "appsettings.json");
        using (var writer = new SettingsService(NullLogger<SettingsService>.Instance, settingsPath))
        {
            await writer.SaveSettingsAsync(new AppSettings { PriceTier1 = 175, GameSourceFolders = [@"D:\Games"] });
            await writer.SaveSettingsAsync(new AppSettings { PriceTier1 = 250, GameSourceFolders = [@"E:\Games"] });
        }

        const string corruptContent = "{ not valid json !!!";
        await File.WriteAllTextAsync(settingsPath, corruptContent);

        using var reader = new SettingsService(NullLogger<SettingsService>.Instance, settingsPath);
        AppSettings loaded = await reader.LoadSettingsAsync();

        Assert.Equal(175, loaded.PriceTier1);
        Assert.Equal([@"D:\Games"], loaded.GameSourceFolders);
        Assert.Equal(corruptContent, await File.ReadAllTextAsync(settingsPath));
    }

    [Fact]
    public async Task LoadSettingsSync_WhenPrimaryCorrupt_RestoresFromBackupWithoutOverwritingCorruptFile()
    {
        string settingsPath = Path.Combine(_tempDir, "appsettings.json");
        using (var writer = new SettingsService(NullLogger<SettingsService>.Instance, settingsPath))
        {
            await writer.SaveSettingsAsync(new AppSettings { PriceTier2 = 333 });
            await writer.SaveSettingsAsync(new AppSettings { PriceTier2 = 444 });
        }

        const string corruptContent = "null";
        await File.WriteAllTextAsync(settingsPath, corruptContent);

        using var reader = new SettingsService(NullLogger<SettingsService>.Instance, settingsPath);
        AppSettings loaded = reader.LoadSettingsSync();

        Assert.Equal(333, loaded.PriceTier2);
        Assert.Equal(corruptContent, await File.ReadAllTextAsync(settingsPath));
    }

    [Fact]
    public async Task LoadSettingsAsync_WhenCorruptAndNoBackup_ReturnsDefaultsWithoutOverwritingCorruptFile()
    {
        string settingsPath = Path.Combine(_tempDir, "appsettings.json");
        _ = Directory.CreateDirectory(_tempDir);
        const string corruptContent = "{ truncated";
        await File.WriteAllTextAsync(settingsPath, corruptContent);

        using var reader = new SettingsService(NullLogger<SettingsService>.Instance, settingsPath);
        AppSettings loaded = await reader.LoadSettingsAsync();

        Assert.Equal(100, loaded.PriceTier1);
        Assert.Equal(corruptContent, await File.ReadAllTextAsync(settingsPath));
    }

    [Fact]
    public async Task LoadAndSave_ReturnIsolatedCopies_SoCallerMutationsDoNotCorruptCache()
    {
        string settingsPath = Path.Combine(_tempDir, "appsettings.json");
        using var service = new SettingsService(NullLogger<SettingsService>.Instance, settingsPath);

        var input = new AppSettings { PriceTier1 = 120, GameSourceFolders = [@"D:\Games"] };
        await service.SaveSettingsAsync(input);

        // Mutating the saved instance after SaveSettingsAsync must not affect the cached copy.
        input.PriceTier1 = 999;
        input.GameSourceFolders.Add(@"Z:\Mutated");

        AppSettings loaded1 = await service.LoadSettingsAsync();
        Assert.Equal(120, loaded1.PriceTier1);
        Assert.Equal([@"D:\Games"], loaded1.GameSourceFolders);

        // Mutating the loaded instance must not affect subsequent LoadSettingsSync/Async calls.
        loaded1.PriceTier1 = 888;
        loaded1.GameSourceFolders.Add(@"Y:\Mutated");

        AppSettings loaded2 = service.LoadSettingsSync();
        Assert.Equal(120, loaded2.PriceTier1);
        Assert.Equal([@"D:\Games"], loaded2.GameSourceFolders);
    }

    [Fact]
    public async Task SaveSettingsAsync_ConcurrentSaves_PreserveValidJsonAndBackup()
    {
        string settingsPath = Path.Combine(_tempDir, "appsettings.json");
        using var service = new SettingsService(NullLogger<SettingsService>.Instance, settingsPath);

        Task[] tasks = Enumerable.Range(1, 12)
            .Select(i => service.SaveSettingsAsync(new AppSettings
            {
                PriceTier1 = 100 + i,
                GameSourceFolders = [$@"D:\Games{i}"]
            }))
            .ToArray();

        await Task.WhenAll(tasks);

        using var freshReader = new SettingsService(NullLogger<SettingsService>.Instance, settingsPath);
        AppSettings loaded = await freshReader.LoadSettingsAsync();
        Assert.InRange(loaded.PriceTier1, 101, 112);
        Assert.True(File.Exists(settingsPath + ".bak"));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
    }

    [Fact]
    public async Task LoadSettingsAsync_WhenPrimaryAndBackupAreBothCorrupt_ReturnsDefaultsWithoutOverwritingEither()
    {
        string settingsPath = Path.Combine(_tempDir, "appsettings.json");
        string backupPath = settingsPath + ".bak";
        _ = Directory.CreateDirectory(_tempDir);
        const string corruptPrimary = "{ primary corrupt";
        const string corruptBackup = "{ backup corrupt";
        await File.WriteAllTextAsync(settingsPath, corruptPrimary);
        await File.WriteAllTextAsync(backupPath, corruptBackup);

        using SettingsService reader = new(NullLogger<SettingsService>.Instance, settingsPath);
        AppSettings loaded = await reader.LoadSettingsAsync();

        Assert.Equal(100, loaded.PriceTier1);
        Assert.Equal(corruptPrimary, await File.ReadAllTextAsync(settingsPath));
        Assert.Equal(corruptBackup, await File.ReadAllTextAsync(backupPath));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
