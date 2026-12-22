using Aronia.Testing;
using Microsoft.Extensions.Logging;

namespace Aronia.IntegrationTests;

/// <summary>The log file of <c>ARONIA_TEST_LOG</c>.</summary>
public sealed class FileLoggerTests
{
    [Fact]
    public void A_message_with_half_a_surrogate_pair_is_written()
    {
        var path = Path.GetTempFileName();
        try
        {
            using var provider = new FileLoggerProvider(path);
            provider.CreateLogger("test").LogWarning("Half: {Text}.", "\ud800");
            Assert.Contains("Half: \ufffd.", File.ReadAllText(path), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
