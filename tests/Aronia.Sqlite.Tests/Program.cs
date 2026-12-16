using System.Globalization;

namespace Aronia.Sqlite.Tests;

/// <summary>The test runner's entry point, and the second process some tests start (<see cref="OtherProcess"/>).</summary>
internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args is [OtherProcess.Argument, var path, var seconds, var writes])
        {
            return await HostAsync(path, TimeSpan.FromSeconds(int.Parse(seconds, CultureInfo.InvariantCulture)), writes == "writes");
        }
        return args.Any(a => a is "--server" or "--internal-msbuild-node")
            ? await Xunit.MicrosoftTestingPlatform.TestPlatformTestFramework.RunAsync(args, SelfRegisteredExtensions.AddSelfRegisteredExtensions)
            : await Xunit.Runner.InProc.SystemConsole.ConsoleRunner.Run(args);
    }

    /// <summary>Opens the database as a host does, says so, and keeps it until its input ends; meanwhile it writes, and says what is committed.</summary>
    private static async Task<int> HostAsync(string path, TimeSpan wait, bool writes)
    {
        using var storage = new SqliteStorage(new SqliteStorageOptions { Path = path, LockTimeout = wait });
        try
        {
            await storage.MigrateAsync(CancellationToken.None);
        }
        catch (Aronia.Hosting.AroniaStartupException ex)
        {
            Console.WriteLine("refused " + ex.Message);
            return 1;
        }
        Console.WriteLine("ready");
        var stop = Task.Run(Console.In.ReadToEnd);
        for (var i = 1; !stop.IsCompleted; i++)
        {
            if (!writes)
            {
                await stop;
                break;
            }
            await storage.Connections.WriteAsync(db => db.Execute("INSERT INTO test_rows VALUES ($1, zeroblob(3000))", Sql.Int(i)), CancellationToken.None);
            Console.WriteLine(i.ToString(CultureInfo.InvariantCulture));
        }
        return 0;
    }
}
