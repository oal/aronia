using Microsoft.Extensions.Logging;
using Aronia.Hosting;
using Aronia.Storage;

namespace Aronia.Core.Tests;

/// <summary>The rule on a database a newer version has upgraded, which both storage providers ask.</summary>
public sealed class NewerDatabaseTests
{
    private sealed class Captured : ILogger<NewerDatabase>
    {
        public List<(LogLevel Level, string Message)> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public void It_is_refused_unless_the_setting_says_otherwise()
    {
        var message = Assert.Throws<AroniaStartupException>(() => new NewerDatabase().Check("site", ["0014_b", "0015_c"], "0013_a")).Message;
        foreach (var said in new[] { "'site'", "0014_b, 0015_c", "0013_a", "Aronia:Storage:AllowNewerDatabase", "Aronia__Storage__AllowNewerDatabase=true", "a backup from before the upgrade" })
        {
            Assert.Contains(said, message, StringComparison.Ordinal);
        }
        Assert.Equal(message, Assert.Throws<AroniaStartupException>(() => new NewerDatabase(new StorageOptions()).Check("site", ["0014_b", "0015_c"], "0013_a")).Message);
    }

    [Fact]
    public void With_the_setting_it_is_one_warning_however_often_it_is_asked()
    {
        var logger = new Captured();
        var rule = new NewerDatabase(new StorageOptions { AllowNewerDatabase = true }, logger);
        rule.Check("site", ["0014_b"], "0013_a");
        rule.Check("site", ["0014_b"], "0013_a");
        var (level, message) = Assert.Single(logger.Lines);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains("0014_b", message, StringComparison.Ordinal);
        Assert.Contains("Aronia:Storage:AllowNewerDatabase", message, StringComparison.Ordinal);
    }
}
