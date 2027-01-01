namespace Aronia.Live;

/// <summary>
/// <c>Aronia:Live</c>: presence and the live stream (docs/spec/13-admin.md#live-updates). Field claims do not depend on
/// <see cref="Enabled"/>.
/// </summary>
public sealed class LiveOptions
{
    public const string Section = "Aronia:Live";

    /// <summary>Whether presence and the live stream are on (default true). Off refuses their operations and answers no hints.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The most live streams one token may hold on a replica (default 4).</summary>
    public int StreamsPerToken { get; set; } = 4;

    /// <summary>The most live streams one person may hold on a replica, over all their tokens (default 20).</summary>
    public int StreamsPerPerson { get; set; } = 20;

    /// <summary>The most live streams one replica serves (default 200).</summary>
    public int Streams { get; set; } = 200;

    /// <summary>How often an open form reports its presence (default 15 seconds).</summary>
    public TimeSpan PresenceInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How long a presence row lasts after its last report (default 45 seconds).</summary>
    public TimeSpan PresenceLifetime { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>How long an agent's write shows it as present (default 60 seconds).</summary>
    public TimeSpan AgentPresence { get; set; } = TimeSpan.FromSeconds(60);
}
