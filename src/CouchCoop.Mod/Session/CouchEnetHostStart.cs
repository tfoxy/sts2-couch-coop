using System.Runtime.CompilerServices;
using CouchCoop.Mod.Patches;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;

namespace CouchCoop.Mod.Session;

/// <summary>Starts the ENet listeners owned by the mod, with loopback admission by default.</summary>
internal static class CouchEnetHostStart
{
    internal const string AllowLanEnvVar = "COUCHCOOP_ENET_ALLOW_LAN";
    private static readonly Lazy<bool> LoopbackReady = new(PrepareLoopbackStart);

    internal static bool LanAllowed => System.Environment.GetEnvironmentVariable(AllowLanEnvVar) == "1";

    internal static NetErrorInfo? Start(ENetHost host, ushort port, int maxClients)
    {
        if (LanAllowed)
        {
            CouchCoopHostTransport.Log($"binding ENet port {port} with network access enabled ({AllowLanEnvVar}=1).");
            return host.StartHost(port, maxClients);
        }
        if (!LoopbackReady.Value) return new NetErrorInfo(Error.Unavailable);
        try
        {
            var error = StartLoopback(host, port, maxClients);
            if (error is null) CouchCoopHostTransport.Log($"ENet bound 127.0.0.1:{port}.");
            return error;
        }
        catch (Exception exception)
        {
            CouchCoopHostTransport.LogWarning($"ENet loopback start failed ({exception.GetType().Name}: {exception.Message}).");
            return new NetErrorInfo(Error.Unavailable);
        }
    }

    // A reverse patch gives the mod its own entry point while the game's own ENet hosting keeps its normal bind.
    // If the game changes the bind call, installation fails and this entry point never starts a listener.
    private static bool PrepareLoopbackStart()
    {
        try
        {
            var original = AccessTools.Method(typeof(ENetHost), nameof(ENetHost.StartHost), [typeof(ushort), typeof(int)])
                ?? throw new MissingMethodException(nameof(ENetHost.StartHost));
            var standin = AccessTools.Method(typeof(CouchEnetHostStart), nameof(StartLoopback));
            var transpiler = AccessTools.Method(typeof(CouchEnetHostStart), nameof(RewriteBind));
            Harmony.ReversePatch(original, new HarmonyMethod(standin), transpiler);
            return true;
        }
        catch (Exception exception)
        {
            CouchCoopHostTransport.LogWarning($"ENet loopback bind unavailable, listener disabled ({exception.GetType().Name}: {exception.Message}).");
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static NetErrorInfo? StartLoopback(ENetHost host, ushort port, int maxClients)
        => throw new InvalidOperationException("ENet loopback start was not installed.");

    internal static IEnumerable<CodeInstruction> RewriteBind(IEnumerable<CodeInstruction> instructions)
        => HostCallRewriter.ReplaceExactlyOne(instructions,
            AccessTools.Method(typeof(ENetConnection), nameof(ENetConnection.CreateHostBound),
                [typeof(string), typeof(int), typeof(int), typeof(int), typeof(int), typeof(int)]),
            AccessTools.Method(typeof(CouchEnetHostStart), nameof(BindLoopback)));

    private static Error BindLoopback(ENetConnection connection, string _, int port, int maxPeers,
        int maxChannels, int inBandwidth, int outBandwidth)
        => connection.CreateHostBound("127.0.0.1", port, maxPeers, maxChannels, inBandwidth, outBandwidth);
}
