namespace CouchCoop.Mod.Extensions;

/// <summary>What a fork's code is given at startup.</summary>
internal sealed record ExtensionContext(bool IsSeat, HostEvents Events);

/// <summary>
/// The place for a fork's own code (docs/forks.md): a new file in this folder gives <c>Register</c> a body. With no
/// body the compiler drops the call.
/// </summary>
internal static partial class CouchCoopExtensions
{
    static partial void Register(ExtensionContext context);

    internal static void Start(bool isSeat) => Run(context => Register(context), isSeat);

    internal static void Run(Action<ExtensionContext> register, bool isSeat) =>
        register(new ExtensionContext(isSeat, HostEvents.Shared));
}
