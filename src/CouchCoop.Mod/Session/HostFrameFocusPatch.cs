using System.Reflection;
using CouchCoop.Mod.Runtime;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes;

namespace CouchCoop.Mod.Session;

internal static class HostFrameFocusPatch
{
    internal static MethodInfo Resolve()
        => typeof(NBackgroundModeHandler).GetMethod(nameof(NBackgroundModeHandler._Notification),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly, [typeof(int)])
            ?? throw new MissingMethodException(typeof(NBackgroundModeHandler).FullName, nameof(NBackgroundModeHandler._Notification));

    internal static void Apply()
        => new Harmony("com.couchcoop.host-frame-focus").Patch(Resolve(),
            prefix: new HarmonyMethod(typeof(HostFrameFocusPatch), nameof(BeforeFocus)),
            postfix: new HarmonyMethod(typeof(HostFrameFocusPatch), nameof(AfterFocus)));

    private static void BeforeFocus(int what, out int? __state)
        => __state = what == Node.NotificationWMWindowFocusIn || what == Node.NotificationWMWindowFocusOut ? Engine.MaxFps : null;

    private static void AfterFocus(NBackgroundModeHandler __instance, int what, int? __state)
    {
        if (__state is int before && HostViewFrameCap.Process.FocusChanged(what == Node.NotificationWMWindowFocusIn, before, Engine.MaxFps))
            // Already on the game thread: a dispatch to it would count as work of an unused mod.
            GameDeferred.Delay(__instance.GetTree(), 0, HostViewFrameCap.Process.Restore);
    }
}
