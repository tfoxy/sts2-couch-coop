import { resolve } from "node:path";

export function rendererSourceRoots(repoRoot) {
  if (Object.hasOwn(process.env, "COUCHCOOP_GSW_ROOT")) {
    throw new Error("COUCHCOOP_GSW_ROOT was renamed. Set COUCHCOOP_SCENEWIRE_ROOT and COUCHCOOP_SCENE_WEB_ROOT instead.");
  }
  return {
    spirectlRoot: resolve(process.env.COUCHCOOP_SPIRECTL_ROOT || resolve(repoRoot, "../spirectl")),
    scenewireRoot: resolve(process.env.COUCHCOOP_SCENEWIRE_ROOT || resolve(repoRoot, "../godot-scenewire")),
    sceneWebRoot: resolve(process.env.COUCHCOOP_SCENE_WEB_ROOT || resolve(repoRoot, "../godot-scene-web"))
  };
}
