namespace CouchCoop.Mod.Session;

// The renderer outlives the reloadable server. Bind the lease and the atomic publication to that host.
public interface ISessionRenderer
{
    SessionRenderer SessionRenderer { get; }
    SessionPublication SessionPublication { get; }
}

public sealed record SessionPublication(string State, bool Ready, int Width, int Height, long Epoch, long Revision,
    string? SessionId, string? ShaderMode,
    (string Listen, string Token, string CertificateHash, string RootSize, int StreamVersion)? Snapshot)
{
    public override string ToString() => $"SessionPublication {State} {Revision}";
}

public sealed class SessionRenderer
{
    public const string PagePrefix = "session:";
    public const string ProfilePagePrefix = PagePrefix + "profile:";
    // Ends the page id of a client that runs the game's own shaders. Any other session page needs a capture that
    // withholds them, because its client refuses shader code.
    public const string HostShadersSuffix = ":host-shaders";
    public static bool RequiresParametersOnly(string page) => page.StartsWith(PagePrefix, StringComparison.Ordinal)
        && !page.EndsWith(HostShadersSuffix, StringComparison.Ordinal);
    private string? _owner;
    public bool Claim(string owner) => Interlocked.CompareExchange(ref _owner, owner, null) is null;
    public bool Owns(string owner) => Volatile.Read(ref _owner) == owner;
    public void Release(string owner) => Interlocked.CompareExchange(ref _owner, null, owner);
}
