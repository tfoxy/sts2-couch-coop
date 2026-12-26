using System.Reflection;

namespace CouchCoop.Mod.Session;

/// <summary>
/// The touch mod's interface as CouchCoop uses it, one member for one of the mod's. Game thread only.
/// </summary>
internal interface ITouchMod
{
    int ApiVersion { get; }
    bool Start(string storageModId);
    string Describe();
    string? Get(string key);
    IDisposable BeginSession(string valuesJson);
    bool SetSession(string key, string json);
    IDisposable Suppress();
    void SetStreamed(bool streamed);
    string HandGestures { get; }
    event Action<string>? Changed;
    /// <summary>A copy without it never raises it.</summary>
    event Action<string>? Chosen;
}

/// <summary>
/// A copy of the mod reached by reflection alone: the mod is optional, so no CouchCoop assembly refers to it.
/// </summary>
internal sealed class ReflectedTouchMod : ITouchMod
{
    /// <summary>The interface version the members below belong to.</summary>
    internal const int Version = 1;

    private const string ApiType = "BetterTouch.Api";

    private readonly Func<string, bool> _start = null!;
    private readonly Func<string> _describe = null!;
    private readonly Func<string, string?> _get = null!;
    private readonly Func<string, IDisposable> _beginSession = null!;
    private readonly Func<string, string, bool> _setSession = null!;
    private readonly Func<IDisposable> _suppress = null!;
    private readonly Action<bool> _setStreamed = null!;
    private readonly Func<string> _handGestures = null!;
    private readonly EventInfo _changed = null!;
    // Null for a copy that does not have it.
    private readonly EventInfo? _chosen;

    /// <summary>A copy of another version is left unbound: only its <see cref="ApiVersion"/> means anything.</summary>
    private ReflectedTouchMod(Type api)
    {
        ApiVersion = Bind<Func<int>>(api, "get_ApiVersion")();
        if (ApiVersion != Version) return;

        _start = Bind<Func<string, bool>>(api, "Start");
        _describe = Bind<Func<string>>(api, "Describe");
        _get = Bind<Func<string, string?>>(api, "Get");
        _beginSession = Bind<Func<string, IDisposable>>(api, "BeginSession");
        _setSession = Bind<Func<string, string, bool>>(api, "SetSession");
        _suppress = Bind<Func<IDisposable>>(api, "Suppress");
        _setStreamed = Bind<Action<bool>>(api, "SetStreamed");
        _handGestures = Bind<Func<string>>(api, "get_HandGestures");
        _changed = api.GetEvent("Changed", BindingFlags.Public | BindingFlags.Static)
            ?? throw new MissingMemberException(api.FullName, "Changed");
        _chosen = api.GetEvent("Chosen", BindingFlags.Public | BindingFlags.Static);
    }

    /// <summary>The copy in the loaded assembly of that name, or null if none is loaded.</summary>
    internal static ITouchMod? Find(string assemblyName)
        => AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(candidate =>
            candidate.GetName().Name == assemblyName) is { } loaded ? From(loaded) : null;

    internal static ITouchMod From(Assembly assembly)
        => From(assembly.GetType(ApiType, throwOnError: true)!);

    internal static ITouchMod From(Type api) => new ReflectedTouchMod(api);

    public int ApiVersion { get; }
    public bool Start(string storageModId) => _start(storageModId);
    public string Describe() => _describe();
    public string? Get(string key) => _get(key);
    public IDisposable BeginSession(string valuesJson) => _beginSession(valuesJson);
    public bool SetSession(string key, string json) => _setSession(key, json);
    public IDisposable Suppress() => _suppress();
    public void SetStreamed(bool streamed) => _setStreamed(streamed);
    public string HandGestures => _handGestures();

    public event Action<string>? Changed
    {
        add => _changed.AddEventHandler(null, value);
        remove => _changed.RemoveEventHandler(null, value);
    }

    public event Action<string>? Chosen
    {
        add => _chosen?.AddEventHandler(null, value);
        remove => _chosen?.RemoveEventHandler(null, value);
    }

    private static T Bind<T>(Type api, string name) where T : Delegate
    {
        var parameters = typeof(T).GetMethod("Invoke")!.GetParameters().Select(p => p.ParameterType).ToArray();
        var method = api.GetMethod(name, BindingFlags.Public | BindingFlags.Static, parameters)
            ?? throw new MissingMethodException(api.FullName, name);
        return method.CreateDelegate<T>();
    }
}
