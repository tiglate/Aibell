using System.Runtime.CompilerServices;
using Aibell.Infrastructure.Storage;

namespace Aibell.Infrastructure.Tests;

internal static class TestDatabaseConfiguration
{
    [ModuleInitializer]
    internal static void Initialize() => SqliteTrackRepository.DefaultDurableWrites = false;
}
