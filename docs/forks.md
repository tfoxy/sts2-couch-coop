# Code of your own in a fork

A fork can add its own code to the mod in files that this repository does not have, so that merging a new version
rarely conflicts there. This place is easy to find, but it may change in any version. Check this page after each merge.
The code is compiled into your build: no other assembly is loaded.

Keep fork code in new files and keep changes to existing files small. The
[client has a page of its own](https://github.com/tfoxy/godot-couch-client/blob/main/docs/forks.md).

## The one file

Add a `.cs` file to `src/CouchCoop.Mod/Extensions/` that gives `CouchCoopExtensions.Register` a body. For example,
`src/CouchCoop.Mod/Extensions/MyFork.cs`:

```csharp
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.Extensions;

internal static partial class CouchCoopExtensions
{
    static partial void Register(ExtensionContext context)
    {
        context.Events.Subscribe(happened =>
        {
            if (happened is PlayerConnected joined)
                CouchCoopLog.Info($"my-fork: {joined.PlayerName ?? "someone"} connected");
            if (happened is StreamStopped stopped)
                CouchCoopLog.Warn($"my-fork: the stream stopped ({stopped.Reason}), seat={stopped.IsSeat}");
        });
    }
}
```

- `Register` is called once at startup, before the browser server starts, in the host and in each seat process.
  `context.IsSeat` says which one this is.
- An error in it is logged and the mod goes on.
- One body per build: C# allows only one, so call your other files from it.

## Events

`context.Events.Subscribe` takes a listener and returns an `IDisposable` that ends it. Every event has `At`, its time.

| Event | Other fields | Raised | In |
| --- | --- | --- | --- |
| `PlayerConnected` | `ConnectionId`, `PlayerName` | a device finishes joining | the host |
| `PlayerJoinFailed` | `ConnectionId`, `PlayerName`, `Code` | a join fails, once per attempt | the host |
| `PlayerLeft` | `ConnectionId`, `PlayerName` | a device that had joined is gone | the host |
| `StreamStopped` | `IsSeat`, `Reason` | the picture stream fails | the process that streams |

- Player events are per device: two devices that show one player raise one each. `PlayerName` can be null.
- Each `PlayerConnected` is followed by exactly one `PlayerLeft`: when the connection goes, when it starts another
  attempt, or when the hosting or the run ends.
- `StreamStopped` comes from a seat, or from the host for its own view. It names no connection, because one stream
  serves several pages. It is raised once until a stream has started again, and not when a stream stops because nobody
  watches. `Reason` is a short code.
- No event holds an address. For the details of a failure, ask `ConnectionRegistry.Shared.BuildReport`.

Listeners run one at a time and in order, on another thread: anything that touches game objects has to go to the game's
main thread. A listener that throws is logged and the others still run. When more than 256 events are waiting, the
oldest are dropped.

`ModConfig`, the cache and the wire between the mod and its clients have no place for forks.
