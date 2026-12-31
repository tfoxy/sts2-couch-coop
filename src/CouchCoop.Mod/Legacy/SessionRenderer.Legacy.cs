namespace CouchCoop.Mod.Session;

public sealed partial class SessionRenderer
{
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
