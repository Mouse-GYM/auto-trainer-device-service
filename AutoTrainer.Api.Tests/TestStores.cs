using AutoTrainer.Api.Data;
using AutoTrainer.Api.Data.Stores;
using AutoTrainer.Api.Options;
using Microsoft.Extensions.Logging.Abstractions;

namespace AutoTrainer.Api.Tests;

// A real AnimalDataStore over temp per-animal files plus a real, migrated in-memory DeviceDataStore.
internal sealed class TestStores : IDisposable
{
    private readonly string _root;

    public TestStores()
    {
        _root = Path.Combine(Path.GetTempPath(), "atstores-" + Guid.NewGuid().ToString("N"));
        Storage = new SqliteStorage(
            Microsoft.Extensions.Options.Options.Create(new DataOptions { SQLLiteLocation = _root }),
            NullLogger<SqliteStorage>.Instance);
        Storage.EnsureDirectories(out _);
        AnimalFactory = new AnimalDbContextFactory(Storage);
        (DeviceFactory, Device) = TestDeviceStore.CreateMigrated();
        Animal = new AnimalDataStore(AnimalFactory, Storage, Device, NullLogger<AnimalDataStore>.Instance);
    }

    public SqliteStorage Storage { get; }
    public AnimalDbContextFactory AnimalFactory { get; }
    public TestDeviceDbContextFactory DeviceFactory { get; }
    public DeviceDataStore Device { get; }
    public AnimalDataStore Animal { get; }

    public AnimalDbContext AnimalDb(string identifier) => AnimalFactory.Create(identifier);

    public DeviceDbContext DeviceDb() => DeviceFactory.CreateDbContext();

    public void Dispose()
    {
        DeviceFactory.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
