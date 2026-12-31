// TWO-SIDED LOCKSTEP (vitest side). The names the seat's C# RenderStreamItemTagger assigns and the names the
// prediction trace's scenes carry are two copies of one table, tests/fixtures/render-stream/item-groups.json. The C#
// runner (RenderStreamPairingTests) asserts its `<Role>Group` consts equal it; this asserts the `RS_GROUP_<ROLE>`
// exports do, so a name changed on one side only fails here instead of leaving the trace describing another game.
// `describe`, `it` and `expect` are Vitest globals: this folder has no packages of its own.
import { readFileSync } from "node:fs";

import * as groups from "./groups";

const fixture: Record<string, string> = Object.fromEntries(
  Object.entries(
    JSON.parse(readFileSync(new URL("../../tests/fixtures/render-stream/item-groups.json", import.meta.url), "utf8")) as
      Record<string, string>
  ).filter(([role]) => !role.startsWith("_"))
);

const PREFIX = "RS_GROUP_";

describe("prediction trace group names", () => {
  it("export exactly the shared table (RS_GROUP_<ROLE> ↔ role)", () => {
    const exported = Object.fromEntries(
      Object.entries(groups)
        .filter(([name]) => name.startsWith(PREFIX))
        .map(([name, value]) => [name.slice(PREFIX.length).toLowerCase(), value])
    );
    expect(Object.keys(fixture)).toHaveLength(17);
    expect(exported).toEqual(fixture);
  });
});
