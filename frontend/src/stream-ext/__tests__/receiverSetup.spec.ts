import { readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import * as ts from "typescript";
import { expect, it } from "vitest";

it("keeps browser UI dependencies out of the receiver setup runtime graph", () => {
  const here = dirname(fileURLToPath(import.meta.url));
  const config = ts.getParsedCommandLineOfConfigFile(resolve(here, "../../../tsconfig.json"), {}, {
    ...ts.sys,
    onUnRecoverableConfigFileDiagnostic: (error) => { throw new Error(ts.flattenDiagnosticMessageText(error.messageText, "\n")); }
  })!;
  const visited = new Set<string>();
  const uiModule = /^(?:vue(?:-i18n)?|@vue)\/|^vue(?:-i18n)?$|(?:^|\/)(?:i18n|mirrorSettings)(?:\/|\.|$)|\.vue$/;
  const domGlobals = /^(?:window|document|HTMLElement|HTMLCanvasElement|Element|MutationObserver|ResizeObserver)$/;
  function walk(path: string): void {
    if (visited.has(path)) return;
    visited.add(path);
    // Walk emitted imports so references to the client and UI types do not become runtime edges.
    const { outputText } = ts.transpileModule(readFileSync(path, "utf8"), {
      fileName: path,
      compilerOptions: { module: ts.ModuleKind.ESNext, target: ts.ScriptTarget.ES2022, verbatimModuleSyntax: true }
    });
    const source = ts.createSourceFile(path, outputText, ts.ScriptTarget.ES2022, false, ts.ScriptKind.JS);
    function checkGlobals(node: ts.Node): void {
      if (ts.isIdentifier(node)) expect(node.text, path).not.toMatch(domGlobals);
      ts.forEachChild(node, checkGlobals);
    }
    checkGlobals(source);
    for (const { fileName } of ts.preProcessFile(outputText, true).importedFiles) {
      expect(fileName, path).not.toMatch(uiModule);
      const dependency = ts.resolveModuleName(fileName, path, config.options, ts.sys).resolvedModule;
      expect(dependency, `${path} imports ${fileName}`).toBeDefined();
      const destination = dependency!.resolvedFileName;
      expect(destination, path).not.toMatch(uiModule);
      expect(destination, path).not.toMatch(/\.d\.[cm]?ts$/);
      walk(destination);
    }
  }
  walk(resolve(here, "../receiverSetup.ts"));
});
