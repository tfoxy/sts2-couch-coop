using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Key = CouchCoop.Mod.Session.CouchCoopStorage.Key;

namespace CouchCoop.Mod.Session;

internal sealed class CouchCoopModStorage
{
    internal static readonly CouchCoopModStorage Shared = new(
        () => Type.GetType("MegaCrit.Sts2.Core.Modding.ModStorage, sts2"),
        CouchCoopStorage.Legacy, CouchCoopLog.Warn);

    private sealed record Bindings(MethodInfo For, MethodInfo ReadText, MethodInfo WriteText, MethodInfo Exists);

    private readonly Lazy<Bindings?> _bindings;
    private readonly Lazy<CouchCoopStorage.IBackend> _backend;

    internal CouchCoopModStorage(Func<Type?> storageType, CouchCoopStorage.FileBackend legacy, Action<string> warn)
    {
        _bindings = new(() => Resolve(storageType()));
        _backend = new(() =>
        {
            var bindings = _bindings.Value ?? throw new TypeLoadException("ModStorage is unavailable on this build");
            try
            {
                var storage = Invoke(bindings.For, null, ["couchcoop"])
                    ?? throw new InvalidOperationException("ModStorage returned no storage for couchcoop");
                return new Backend(bindings, storage, legacy, warn);
            }
            catch (TargetInvocationException exception) when (exception.InnerException is { } inner)
            {
                throw new InvalidOperationException(inner.Message, inner);
            }
        });
    }

    // Metadata only, so the compatibility gate can check signatures without opening game storage.
    internal bool IsAvailable => _bindings.Value is not null;
    internal CouchCoopStorage.IBackend Open() => _backend.Value;

    private static Bindings? Resolve(Type? type)
    {
        if (type is null) return null;

        MethodInfo Require(string name, BindingFlags scope, Type result, Type[] parameters)
        {
            var method = type.GetMethod(name, BindingFlags.Public | BindingFlags.ExactBinding | scope, parameters);
            if (method is null || method.ContainsGenericParameters || method.ReturnType != result)
                throw new MissingMethodException(type.FullName, name);
            return method;
        }

        return new(
            Require("For", BindingFlags.Static, type, [typeof(string)]),
            Require("ReadText", BindingFlags.Instance, typeof(string), [typeof(string)]),
            Require("WriteText", BindingFlags.Instance, typeof(bool), [typeof(string), typeof(string)]),
            Require("Exists", BindingFlags.Instance, typeof(bool), [typeof(string)]));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object? Invoke(MethodInfo method, object? instance, object?[] arguments)
        => method.Invoke(instance, arguments);

    private sealed class Backend(
        Bindings bindings, object storage, CouchCoopStorage.FileBackend legacy, Action<string> warn)
        : CouchCoopStorage.IBackend
    {
        private readonly object _gate = new();

        public bool Exists(Key key)
        {
            var name = CouchCoopStorage.FileName(key);
            lock (_gate)
            {
                try { return (bool)Invoke(bindings.Exists, storage, [name])! || legacy.Exists(key); }
                catch (Exception) { return false; }
            }
        }

        public string? ReadText(Key key)
        {
            var name = CouchCoopStorage.FileName(key);
            lock (_gate)
            {
                try
                {
                    if ((bool)Invoke(bindings.Exists, storage, [name])!)
                        return (string?)Invoke(bindings.ReadText, storage, [name]);
                }
                catch (Exception) { return null; }

                // Keep the existence check and the copy together so a concurrent write takes precedence.
                var text = legacy.Exists(key) ? legacy.ReadText(key) : null;
                if (text is not null) TryWrite(name, text);
                return text;
            }
        }

        public bool WriteText(Key key, string text)
        {
            lock (_gate) return TryWrite(CouchCoopStorage.FileName(key), text);
        }

        public JsonDocument? ReadJson(Key key)
        {
            try { return ReadText(key) is { } text ? JsonDocument.Parse(text) : null; }
            catch (DecoderFallbackException)
            {
                // Legacy JSON can still be read when undecodable bytes are in an unused property.
                warn($"mod-storage copy skipped for {CouchCoopStorage.FileName(key)}: legacy text is not valid UTF-8");
                return legacy.ReadJson(key);
            }
        }

        private bool TryWrite(string name, string text)
        {
            string reason;
            try
            {
                if ((bool)Invoke(bindings.WriteText, storage, [name, text])!) return true;
                reason = "WriteText returned false";
            }
            catch (Exception exception)
            {
                if (exception is TargetInvocationException { InnerException: { } inner }) exception = inner;
                reason = $"{exception.GetType().Name}: {exception.Message}";
            }

            warn($"mod-storage write failed for {name}: {reason}");
            return false;
        }
    }
}
