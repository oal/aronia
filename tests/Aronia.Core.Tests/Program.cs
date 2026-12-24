using System.Globalization;

namespace Aronia.Core.Tests;

/// <summary>The test runner's entry point, and the child process that checks the sorting fixtures in invariant mode.</summary>
internal static class Program
{
    public const string InvariantFixturesArgument = "--sorting-fixtures-invariant";

    /// <summary>The repository root (where Aronia.slnx is).</summary>
    internal static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Aronia.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("The repository root (Aronia.slnx) wasn't found.");
    }

    public static async Task<int> Main(string[] args)
    {
        if (args is [InvariantFixturesArgument])
        {
            try
            {
                var invariant = false;
                try
                {
                    _ = CultureInfo.GetCultureInfo("nb");
                }
                catch (CultureNotFoundException)
                {
                    invariant = true;
                }
                if (!invariant)
                {
                    Console.Error.WriteLine("not running in invariant globalization mode");
                    return 2;
                }
                SortingFixtureTests.CheckFixture();
                Console.WriteLine("ok");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
        }
        return args.Any(a => a is "--server" or "--internal-msbuild-node")
            ? await Xunit.MicrosoftTestingPlatform.TestPlatformTestFramework.RunAsync(args, SelfRegisteredExtensions.AddSelfRegisteredExtensions)
            : await Xunit.Runner.InProc.SystemConsole.ConsoleRunner.Run(args);
    }
}
