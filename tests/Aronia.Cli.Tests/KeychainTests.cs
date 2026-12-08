using Aronia.Cli.Host;

namespace Aronia.Cli.Tests;

/// <summary>
/// Token secrets in the OS keychain (v1, docs/spec/08-agents.md#install-and-connect): the access and refresh tokens go to
/// the keychain and credentials.json keeps the rest; reading brings them back, signing out removes them, a keychain that
/// refuses leaves the secret in the file, and a named config folder (tests, scripts) never touches the keychain unless
/// ARONIA_KEYCHAIN=1 says so. The keychain here is in memory: tests never reach the machine's.
/// </summary>
public sealed class KeychainTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aronia-keychain-").FullName;
    private readonly Dictionary<string, string> _env = new(StringComparer.Ordinal);
    private readonly MemoryVault _vault = new();
    private static readonly Uri Host = new("https://cms.example.com/");

    public KeychainTests() => _env["ARONIA_CONFIG_DIR"] = Path.Combine(_dir, "config");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class MemoryVault : ISecretVault
    {
        public Dictionary<string, string> Entries { get; } = new(StringComparer.Ordinal);

        public bool Refuse { get; set; }

        public string Name => "memory";

        public string? Get(string account) => Entries.GetValueOrDefault(account);

        public bool Set(string account, string secret)
        {
            if (Refuse)
            {
                return false;
            }
            Entries[account] = secret;
            return true;
        }

        public void Remove(string account) => Entries.Remove(account);
    }

    private CredentialStore Store() => new(new CliContext
    {
        Out = TextWriter.Null,
        Error = TextWriter.Null,
        IsTerminal = false,
        WorkingDirectory = _dir,
        GetEnvironmentVariable = name => _env.GetValueOrDefault(name),
        OpenKeychain = _ => _vault,
    });

    private string FileText() => File.ReadAllText(Store().Path);

    private static StoredToken SignIn() => new()
    {
        Token = "aro_access_secret", RefreshToken = "aror_refresh_secret", TokenEndpoint = "https://cms.example.com/oauth/token", Actor = "kari@example.com",
    };

    [Fact]
    public void Secrets_go_to_the_keychain_and_the_file_keeps_the_rest()
    {
        _env["ARONIA_KEYCHAIN"] = "1";
        Store().Save(Host, agent: false, SignIn());
        Store().Save(Host, agent: true, new StoredToken { Token = "aru_agent_secret", Agent = true });

        Assert.DoesNotContain("aro_access_secret", FileText(), StringComparison.Ordinal);
        Assert.DoesNotContain("aror_refresh_secret", FileText(), StringComparison.Ordinal);
        Assert.DoesNotContain("aru_agent_secret", FileText(), StringComparison.Ordinal);
        Assert.Contains("https://cms.example.com/oauth/token", FileText(), StringComparison.Ordinal);
        Assert.Equal("aro_access_secret", _vault.Entries["https://cms.example.com/ user token"]);
        Assert.Equal("aror_refresh_secret", _vault.Entries["https://cms.example.com/ user refresh"]);

        var read = Store().Get(Host, agent: false)!;
        Assert.Equal("aro_access_secret", read.Token);
        Assert.Equal("aror_refresh_secret", read.RefreshToken);
        Assert.Equal("kari@example.com", read.Actor);
        Assert.Null(read.Keychain);
        Assert.Equal("aru_agent_secret", Store().Get(Host, agent: true)!.Token);
        Assert.Null(Store().Get(Host, agent: true)!.RefreshToken);

        // Rotating the refresh token replaces it there; signing out removes both.
        Store().Save(Host, agent: false, SignIn() with { Token = "aro_next", RefreshToken = "aror_next" });
        Assert.Equal("aror_next", Store().Get(Host, agent: false)!.RefreshToken);
        Store().Save(Host, agent: false, null);
        Assert.Null(Store().Get(Host, agent: false));
        Assert.False(_vault.Entries.ContainsKey("https://cms.example.com/ user token"));
        Assert.False(_vault.Entries.ContainsKey("https://cms.example.com/ user refresh"));
    }

    [Fact]
    public void A_secret_gone_from_the_keychain_is_signed_out_and_a_refusing_keychain_leaves_it_in_the_file()
    {
        _env["ARONIA_KEYCHAIN"] = "1";
        Store().Save(Host, agent: false, SignIn());
        _vault.Entries.Clear();
        Assert.Null(Store().Get(Host, agent: false));

        _vault.Refuse = true;
        Store().Save(Host, agent: false, SignIn());
        Assert.Contains("aro_access_secret", FileText(), StringComparison.Ordinal);
        Assert.Equal("aror_refresh_secret", Store().Get(Host, agent: false)!.RefreshToken);
        Assert.Empty(_vault.Entries);
    }

    [Fact]
    public void A_named_config_folder_keeps_secrets_in_the_file_unless_told_otherwise()
    {
        Store().Save(Host, agent: false, SignIn());
        Assert.Empty(_vault.Entries);
        Assert.Contains("aro_access_secret", FileText(), StringComparison.Ordinal);

        // The default config folder uses the keychain; ARONIA_KEYCHAIN=0 keeps the file there too.
        _env.Remove("ARONIA_CONFIG_DIR");
        _env["XDG_CONFIG_HOME"] = Path.Combine(_dir, "xdg");
        Assert.StartsWith(Path.Combine(_dir, "xdg"), Store().Path, StringComparison.Ordinal);
        Store().Save(Host, agent: false, SignIn());
        Assert.Equal("aro_access_secret", _vault.Entries["https://cms.example.com/ user token"]);
        _env["ARONIA_KEYCHAIN"] = "0";
        Store().Save(Host, agent: true, new StoredToken { Token = "aru_agent_secret" });
        Assert.False(_vault.Entries.ContainsKey("https://cms.example.com/ agent token"));
        // A token already in the keychain is still read from it.
        Assert.Equal("aro_access_secret", Store().Get(Host, agent: false)!.Token);
    }
}
