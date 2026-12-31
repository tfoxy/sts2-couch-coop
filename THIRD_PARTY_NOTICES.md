# Third-party notices

CouchCoop release archives include the corresponding license texts under
`licenses/`. The release build derives the JavaScript dependency list from the
committed npm lockfile and fails if a production dependency has no license
file.

| Component | Version / revision | License |
| --- | --- | --- |
| spirectl | revision pinned in `release-dependencies.json` | Apache-2.0 (including NOTICE) |
| godot-scenewire | revision pinned in `release-dependencies.json` | Apache-2.0 (including NOTICE) |
| Couch Client hosted web client and Scenewire receiver (`frontend/`) | godot-couch-client and godot-scenewire revisions pinned in `release-dependencies.json` | Apache-2.0 (including both notices), with bundled dependencies under their own terms in `frontend/licenses.txt` |
| godot-scene-web | revision pinned in `release-dependencies.json` | MIT (including NOTICE) |
| Better Touch (`CouchCoop.BetterTouch.dll`) | sts2-better-touch revision pinned in `release-dependencies.json` | Apache-2.0 |
| Scenewire optional host audio module (`libgrc_fmod`) | revision pinned in `release-dependencies.json` | Apache-2.0; host-game FMOD use notice |
| godot-couch-client, the shared host library (`couch-host/<system>/`) | revision pinned in `release-dependencies.json` | Apache-2.0 (including NOTICE) |
| Shared host library Rust dependencies (cfg-if, getrandom, itoa, libc, memchr, qrcodegen, serde_core, serde_json, zmij; windows-link and windows-sys on Windows) and Rust standard library (statically linked) | versions pinned in godot-couch-client `host/Cargo.lock` | per-component terms and full texts in `licenses/couch-host/<system>/THIRD_PARTY_LICENSES.txt` |
| Windows shared host library mingw-w64 and LLVM runtimes (statically linked) | llvm-mingw `20250709` | full texts in `licenses/couch-host/windows/THIRD_PARTY_LICENSES.txt` |
| QRCoder | 1.6.0 | MIT |
| Font Awesome Free brand SVG icons | 6.7.2 | CC BY 4.0 |
| DeviceDetector.NET | 6.5.2 | Apache-2.0 |
| LiteDB | 5.0.21 | MIT |
| Microsoft.Extensions.DependencyInjection.Abstractions | 10.0.10 | MIT |
| Microsoft.Extensions.Logging.Abstractions | 10.0.10 | MIT |
| System.Diagnostics.DiagnosticSource | 10.0.10 | MIT |
| YamlDotNet | 18.1.0 | MIT |
| Vue and `@vue/*` runtime packages | versions pinned in `frontend/package-lock.json` | MIT |
| vue-i18n and `@intlify/*` runtime packages | versions pinned in `frontend/package-lock.json` | MIT |
| Other npm production dependencies | versions pinned in `frontend/package-lock.json` | license shown in the lockfile and copied into the release license bundle |
| HarfBuzz (embedded WASM) | version recorded by godot-scene-web | Old MIT |
| Emscripten runtime portions (embedded WASM) | version recorded by godot-scene-web | MIT and University of Illinois/NCSA |
| Open Sans Semibold (embedded font) | artifact recorded by godot-scene-web | Apache-2.0 |
| MSDF generator Rust dependencies (runtime WASM) | versions pinned in godot-scene-web `packages/canvas/msdf-generator/Cargo.lock` | per-crate terms in `licenses/msdf-generator/manifest.tsv`; full texts and notices beside it |
| Arm astcenc (statically linked in the capture library) | 5.3.0, revision `bf32abd05eccaf3042170b2a85cebdf0bfee5873`, with one local patch | Apache-2.0; full text in `licenses/render-capture/astcenc-LICENSE.txt` |
| Windows capture libc++, libc++abi, libunwind and compiler-rt (statically linked) | LLVM 20.1.8, revision `87f0227cb60147a26a1eeb4fb06e3b505e9c7261`, in llvm-mingw `20250709` | Apache-2.0 WITH LLVM-exception; full text in `licenses/render-capture/windows/llvm-mingw-LICENSE.txt` |
| Windows capture and net module mingw-w64 CRT headers, startup objects and static runtime libraries | mingw-w64 14.0.0 alpha, distributed in llvm-mingw `20250709` | notices and individual terms in `licenses/render-capture/windows/mingw-w64-runtime-COPYING.txt` |
| Windows net module Rust standard library (statically linked) | Rust 1.95.0, revision `59807616e`, target `x86_64-pc-windows-gnullvm` | MIT OR Apache-2.0 (MIT selected); full text in `licenses/render-capture/windows/rust-std-MIT.txt` |

The Windows toolchain is llvm-mingw release `20250709`, asset
`llvm-mingw-20250709-ucrt-ubuntu-22.04-x86_64.tar.xz`, SHA-256
`60cafae6474c7411174cff1d4ba21a8e46cadbaeb05a1bace306add301628337`, from
<https://github.com/mstorsjo/llvm-mingw/releases/tag/20250709>. The LLVM licence text is
copied unchanged from its `LICENSE.TXT`. The committed mingw-w64 runtime notice is
copied unchanged from that asset's
`x86_64-w64-mingw32/share/mingw32/COPYING.MinGW-w64-runtime.txt` (revision: llvm-mingw
`20250709` distribution; upstream source
<https://github.com/mingw-w64/mingw-w64/blob/master/COPYING.MinGW-w64-runtime.txt>).
The Rust MIT text is copied unchanged from the matching Rust toolchain's
`share/doc/rust/licenses/MIT.txt`; source revision
<https://github.com/rust-lang/rust/tree/59807616e>.
The net module's other Rust dependencies use the versions and per-crate licence texts in
`licenses/render-capture/net/manifest.tsv`. Release `build-info.txt` records the actual
llvm-mingw object, Rust compiler version and Rust target used for that archive.

The optional `libgrc_fmod` host audio module is Scenewire code. Its upstream notice is included
in `licenses/godot-scenewire-NOTICE`, and its licence paragraph is copied from the same revision's
README into `licenses/render-capture/grc_fmod-NOTICE.txt`. CouchCoop ships no FMOD library, header,
import library or bank. The module uses only the host game's already-loaded FMOD libraries inside
that game's process.

The hosted web client and the Scenewire receiver are copyright 2026 Tomás Fox.
The build includes their licence texts and notices in `frontend/licenses.txt`, together
with those of the Rust, WebAssembly and JavaScript components they distribute. The
host serves that file at `/licenses.txt`. The npm lockfile below `frontend/` in this
repository covers the older page, installed in `frontend-legacy/`.

The shared host library is godot-couch-client code (`host/`), loaded by the host's process. Its
licence and notice are `licenses/godot-couch-client-LICENSE` and `licenses/godot-couch-client-NOTICE`.
The licences of everything linked into each system's library are in
`licenses/couch-host/<system>/THIRD_PARTY_LICENSES.txt`, written by that repository's build from the
same `Cargo.lock`.

Slay the Spire 2, Godot, Spine, and FMOD names are used only for
identification/interoperability as described in `NOTICE`. No game assembly or
game asset is included in a CouchCoop release.

## Platform icons

The HTTPS device guide uses the Apple, Android, Windows, Linux, and Firefox Browser
brand SVG icons from [Font Awesome Free 6.7.2](https://github.com/FortAwesome/Font-Awesome/tree/6.7.2/svgs/brands),
Copyright 2024 Fonticons, Inc., licensed under
[Creative Commons Attribution 4.0 International](https://creativecommons.org/licenses/by/4.0/).
The original SVG files are bundled unchanged; the application recolors them for display.
Upstream notices and the full license are included in
`licenses/FontAwesome-Free-6.7.2-LICENSE.txt` and `licenses/FontAwesome-CC-BY-4.0.txt`.
Brand names and logos identify supported platforms and do not imply endorsement.
