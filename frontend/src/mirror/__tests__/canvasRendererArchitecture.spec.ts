import { existsSync, readFileSync, readdirSync, statSync } from "node:fs";
import { dirname, extname, join, relative, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import * as ts from "typescript";
import { describe, expect, it } from "vitest";

const FRONTEND_ROOT = resolve(dirname(fileURLToPath(import.meta.url)), "../../..");
const MIRROR_ROOT = join(FRONTEND_ROOT, "src/mirror");
const CANVAS_ROOT = join(MIRROR_ROOT, "canvas");
const CANVAS_RENDERER_ROOT = join(MIRROR_ROOT, "renderer/canvas");

function sourceFile(path: string): ts.SourceFile {
  return ts.createSourceFile(
    path,
    readFileSync(path, "utf8"),
    ts.ScriptTarget.Latest,
    true,
    ts.ScriptKind.TS,
  );
}

function moduleSpecifiers(source: ts.SourceFile): string[] {
  const specifiers: string[] = [];
  const visit = (node: ts.Node): void => {
    if (
      (ts.isImportDeclaration(node) || ts.isExportDeclaration(node)) &&
      node.moduleSpecifier &&
      ts.isStringLiteral(node.moduleSpecifier)
    ) {
      specifiers.push(node.moduleSpecifier.text);
    } else if (
      ts.isCallExpression(node) &&
      node.expression.kind === ts.SyntaxKind.ImportKeyword &&
      ts.isStringLiteral(node.arguments[0])
    ) {
      specifiers.push(node.arguments[0].text);
    } else if (
      ts.isImportTypeNode(node) &&
      ts.isLiteralTypeNode(node.argument) &&
      ts.isStringLiteral(node.argument.literal)
    ) {
      specifiers.push(node.argument.literal.text);
    }
    ts.forEachChild(node, visit);
  };
  visit(source);
  return specifiers;
}

function candidateModulePaths(path: string): string[] {
  const extension = extname(path);
  const stem = extension ? path.slice(0, -extension.length) : path;
  return [...new Set([
    path,
    path + ".ts",
    path + ".tsx",
    stem + ".ts",
    stem + ".tsx",
    join(path, "index.ts"),
    join(path, "index.tsx"),
    join(stem, "index.ts"),
    join(stem, "index.tsx"),
  ])];
}

function resolveModule(fromPath: string, specifier: string): string | null {
  let candidate: string;
  if (specifier.startsWith(".")) {
    candidate = resolve(dirname(fromPath), specifier);
  } else if (specifier === "@" || specifier.startsWith("@/")) {
    candidate = resolve(FRONTEND_ROOT, "src", specifier.slice(2));
  } else {
    return null;
  }
  return candidateModulePaths(candidate).find((path) => existsSync(path) && statSync(path).isFile()) ?? null;
}

function isWithin(root: string, path: string): boolean {
  const pathRelative = relative(root, path);
  return pathRelative !== "" && pathRelative !== ".." && !pathRelative.startsWith("../");
}

function canvasFiles(path: string): string[] {
  return readdirSync(path, { withFileTypes: true })
    .sort((left, right) => left.name.localeCompare(right.name))
    .flatMap((entry) => {
      const entryPath = join(path, entry.name);
      if (entry.isDirectory()) return canvasFiles(entryPath);
      return entry.isFile() && /\.(?:ts|tsx)$/.test(entry.name) ? [entryPath] : [];
    });
}

function canvasModuleFiles(): string[] {
  return [...canvasFiles(CANVAS_ROOT), ...canvasFiles(CANVAS_RENDERER_ROOT)].sort();
}

function isCanvasModule(path: string): boolean {
  return isWithin(CANVAS_ROOT, path) || isWithin(CANVAS_RENDERER_ROOT, path);
}

function dependencyGraph(files: readonly string[]): Map<string, string[]> {
  const graph = new Map<string, string[]>(files.map((path): [string, string[]] => [path, []]));
  for (const path of files) {
    const dependencies = graph.get(path)!;
    for (const specifier of moduleSpecifiers(sourceFile(path))) {
      const destination = resolveModule(path, specifier);
      if (destination !== null && isCanvasModule(destination)) dependencies.push(destination);
    }
    dependencies.sort();
  }
  return graph;
}

function cyclesIn(graph: Map<string, string[]>): string[][] {
  const visited = new Set<string>();
  const active = new Set<string>();
  const stack: string[] = [];
  const cycles: string[][] = [];
  const visit = (path: string): void => {
    visited.add(path);
    active.add(path);
    stack.push(path);
    for (const dependency of graph.get(path) ?? []) {
      if (active.has(dependency)) {
        cycles.push(
          [...stack.slice(stack.indexOf(dependency)), dependency].map((item) => relative(MIRROR_ROOT, item)),
        );
      } else if (!visited.has(dependency)) {
        visit(dependency);
      }
    }
    stack.pop();
    active.delete(path);
  };
  for (const path of [...graph.keys()].sort()) if (!visited.has(path)) visit(path);
  return cycles;
}

describe("canvas module architecture", () => {
  it("has no cycles across the canvas primitives and the runtimes the stages share", () => {
    const files = canvasModuleFiles();
    expect(files.length).toBeGreaterThan(0);
    expect(cyclesIn(dependencyGraph(files))).toEqual([]);
  });
});
