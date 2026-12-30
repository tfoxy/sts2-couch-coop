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
    public static bool RequiresParametersOnly(string page) => IsSessionPage(page)
        && !page.EndsWith(HostShadersSuffix, StringComparison.Ordinal);
    internal static bool IsSessionPage(string page) => page.StartsWith(PagePrefix, StringComparison.Ordinal);
    public static bool SharingEnabled { get; internal set; }

    private readonly HashSet<string> _owners = new(StringComparer.Ordinal);
    private bool _parametersOnly;

    public bool Claim(string owner, bool parametersOnly)
    {
        lock (_owners)
        {
            if (_owners.Count != 0 && (!SharingEnabled || _parametersOnly != parametersOnly)) return false;
            _parametersOnly = parametersOnly;
            return _owners.Add(owner);
        }
    }

    public bool Owns(string owner)
    {
        lock (_owners) return _owners.Contains(owner);
    }

    internal bool IsSoleOwner(string owner)
    {
        lock (_owners) return _owners.Count == 1 && _owners.Contains(owner);
    }

    public void Release(string owner) => Release(owner, null);

    internal void Release(string owner, long? at)
    {
        lock (_owners)
            if (!_owners.Remove(owner) || _owners.Count != 1) return;

        // Capture checks ownership under its gate. Never enter it holding the renderer lock.
        SessionHandCapture.OwnerReleased(this, at);
    }

    // Legacy pages use the game's shaders. Their page id survives a socket replacement, and the
    // presentation host already fences releases by that page's current socket owner.
    internal bool ClaimLegacy(string page)
    {
        lock (_owners)
        {
            if (_owners.Count != 0 && _parametersOnly) return false;
            _parametersOnly = false;
            _owners.Add("legacy:" + page);
            return true;
        }
    }

    internal void ReleaseLegacy(string page) => Release("legacy:" + page);
}
