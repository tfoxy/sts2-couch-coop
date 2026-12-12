using System.Reflection;
using System.Runtime.CompilerServices;

namespace CouchCoop.Mod.Session;

internal sealed class CouchCoopModHelper
{
    internal static readonly CouchCoopModHelper Shared = new(
        () => Type.GetType("MegaCrit.Sts2.Core.Modding.ModHelper, sts2"));

    private readonly Lazy<MethodInfo?> _getGameVersion;

    internal CouchCoopModHelper(Func<Type?> helperType)
    {
        var type = new Lazy<Type?>(helperType);
        _getGameVersion = new(() => ResolveStringMethod(type.Value, "GetGameVersion"));
    }

    internal bool CanGetGameVersion => _getGameVersion.Value is not null;

    internal void EnsureAvailable()
    {
        if (!CanGetGameVersion)
            throw new MissingMethodException("No supported ModHelper member is available on this build");
    }

    internal string? GetGameVersion()
    {
        try { return _getGameVersion.Value is { } method ? Invoke(method) : null; }
        catch (Exception) { return null; }
    }

    private static MethodInfo? ResolveStringMethod(Type? type, string name)
    {
        var method = type?.GetMethod(name, 0, BindingFlags.Public | BindingFlags.Static | BindingFlags.ExactBinding,
            binder: null, types: Type.EmptyTypes, modifiers: null);
        return method?.ReturnType == typeof(string) ? method : null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string? Invoke(MethodInfo method) => (string?)method.Invoke(null, null);
}
