using System.Runtime.CompilerServices;
using Aronia.TestStorage;

namespace Aronia.Cli.IntegrationTests;

/// <summary>Runs this suite on the storage the environment names (docs/spec/02-architecture.md#sqlite-storage).</summary>
internal static class TestStorageSelection
{
    [ModuleInitializer]
    internal static void Select() => SqliteTestStorage.UseIfSelected();
}
