#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
validator="$root/scripts/validate-macos-iphone-workflow.sh"
workflow="$root/.github/workflows/macos-check.yml"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT

run_validator() {
  COUCHCOOP_WORKFLOW_PATH="$1" bash "$validator" 2>&1
}

expect_reject() {
  label="$1"
  path="$2"
  expected="$3"
  if output="$(run_validator "$path")"; then
    echo "expected $label workflow fixture to fail" >&2
    exit 1
  fi
  printf '%s\n' "$output" | grep -Fq "$expected" || {
    echo "missing $label diagnostic: $output" >&2
    exit 1
  }
}

run_validator "$workflow" >/dev/null

fixture_root="$tmp/fixture-root"
mkdir -p "$fixture_root/tests/CouchCoop.MacOs.GodotHarmonyFixture"
cp "$root/tests/CouchCoop.MacOs.GodotHarmonyFixture/hardened-runtime.entitlements.plist" \
  "$fixture_root/tests/CouchCoop.MacOs.GodotHarmonyFixture/hardened-runtime.entitlements.plist"
sed '/project\/assembly_name=/d' "$root/tests/CouchCoop.MacOs.GodotHarmonyFixture/project.godot" \
  > "$fixture_root/tests/CouchCoop.MacOs.GodotHarmonyFixture/project.godot"
if output="$(COUCHCOOP_VALIDATE_REPO_ROOT="$fixture_root" COUCHCOOP_WORKFLOW_PATH="$workflow" bash "$validator" 2>&1)"; then
  echo "expected missing Godot assembly binding fixture to fail" >&2
  exit 1
fi
printf '%s\n' "$output" | grep -Fq "Godot fixture project must bind the generated assembly name explicitly" || {
  echo "missing Godot assembly binding diagnostic: $output" >&2
  exit 1
}

cp "$workflow" "$tmp/webkit-toggle.yml"
sed '0,/run_webkit:/s//removed_webkit:/' "$workflow" > "$tmp/webkit-toggle.yml"
expect_reject webkit-toggle "$tmp/webkit-toggle.yml" "run_webkit dispatch input is missing"

sed '/COUCHCOOP_COUCH_CLIENT_COMMIT: /d' "$workflow" > "$tmp/client-commit.yml"
expect_reject client-commit "$tmp/client-commit.yml" "the dispatched godot-couch-client commit must reach every job"

for job in snapshot iphone_webkit macos_arm macos_intel; do
  awk -v job="$job" '
    /^  [a-z0-9_]+:$/ { selected = ($0 == "  " job ":") }
    selected && /checkout-couch-client\.sh/ { next }
    { print }
  ' "$workflow" > "$tmp/$job-no-client.yml"
  expect_reject "$job-no-client" "$tmp/$job-no-client.yml" "$job must check out godot-couch-client"
done

sed '/build-couch-host\.sh --target macos/d' "$workflow" > "$tmp/capture-no-host.yml"
expect_reject capture-no-host "$tmp/capture-no-host.yml" "macOS capture job must include: bash scripts/build-couch-host.sh"

for job in macos_arm macos_intel; do
  awk -v job="$job" '
    /^  [a-z0-9_]+:$/ { selected = ($0 == "  " job ":") }
    selected && /node scripts\/check-couch-host\.mjs/ { next }
    { print }
  ' "$workflow" > "$tmp/$job-no-host-check.yml"
  expect_reject "$job-no-host-check" "$tmp/$job-no-host-check.yml" "$job must check the shipped host library"
  awk -v job="$job" '
    /^  [a-z0-9_]+:$/ { selected = ($0 == "  " job ":") }
    selected && /- name: Check the shared host library and QR fallback/ { sub(/QR fallback/, "old comparison") }
    { print }
  ' "$workflow" > "$tmp/$job-wrong-host-check.yml"
  expect_reject "$job-wrong-host-check" "$tmp/$job-wrong-host-check.yml" "$job must check the shipped host library"

done

sed 's/\(inputs.run_intel == true\) || inputs.couch_client_commit != ..)/\1)/' \
  "$workflow" > "$tmp/intel-commit.yml"
expect_reject intel-commit "$tmp/intel-commit.yml" "a replacement client commit must run the Intel job"

cp "$workflow" "$tmp/serial-mac.yml"
printf '\n# %s\n' 'needs: [policy, iphone_webkit]' >> "$tmp/serial-mac.yml"
expect_reject serial-mac "$tmp/serial-mac.yml" "Mac jobs must not wait for the independent WebKit job"

for job in macos_arm macos_intel; do
  awk -v job="$job" '
    /^  [a-z0-9_]+:$/ { selected = ($0 == "  " job ":") }
    selected && /needs: \[policy, snapshot\]/ { sub(/\[policy, snapshot\]/, "policy") }
    { print }
  ' "$workflow" > "$tmp/$job-no-snapshot.yml"
  expect_reject "$job-no-snapshot" "$tmp/$job-no-snapshot.yml" \
    "$job must depend on policy and snapshot"

  awk -v job="$job" '
    /^  [a-z0-9_]+:$/ { selected = ($0 == "  " job ":") }
    { print }
    selected && /steps:/ {
      print "      - name: Build forbidden Mac package"
      print "        timeout-minutes: 55"
      print "        run: scripts/package-release.sh --snapshot"
    }
  ' "$workflow" > "$tmp/$job-package.yml"
  expect_reject "$job-package" "$tmp/$job-package.yml" "$job must not run package-release.sh"

  awk -v job="$job" '
    /^  [a-z0-9_]+:$/ { selected = ($0 == "  " job ":") }
    selected && /path: sources\/sts2-couch-coop\/dist\// { sub(/dist\//, "removed/") }
    { print }
  ' "$workflow" > "$tmp/$job-download.yml"
  expect_reject "$job-download" "$tmp/$job-download.yml" "$job must download the Linux snapshot"
done

for job in macos_arm macos_intel; do
  for field in build-id stock-id hardened-condition stock-out hardened-out slice-facts upload-condition upload-path upload-retention entitlement-loop \
    runtime-url runtime-sha runtime-dir runtime-count runtime-hostfxr runtime-export runtime-checksum runtime-order \
    stock-dotnet-root stock-expect-framework hardened-dotnet-root hardened-expect-framework private-facts job-dotnet-root; do
    awk -v job="$job" -v field="$field" '
      /^  [a-z0-9_]+:$/ { selected = ($0 == "  " job ":") }
      /^      - name:/ {
        upload = /Upload Godot Harmony fixture diagnostics/
        stock = /Run the stock Godot .NET Harmony fixture/
        hardened = /Run the ad-hoc hardened Godot .NET fixture/
      }
      selected {
        if (field == "build-id") sub(/id: build_fixtures/, "id: removed_build")
        if (field == "stock-id") sub(/id: godot_fixture_stock/, "id: removed_stock")
        if (field == "hardened-condition" && /steps.build_fixtures.outcome/) sub(/!cancelled\(\)/, "success()")
        if (field == "stock-out" && /--out/) sub(/fixture\/stock/, "fixture/removed")
        if (field == "hardened-out" && /--out/) sub(/fixture\/hardened/, "fixture/removed")
        if (field == "slice-facts") sub(/for arch in arm64 x86_64/, "for arch in arm64")
        if (field == "upload-condition" && upload) sub(/if: always\(\)/, "if: success()")
        if (field == "upload-path" && upload) sub(/runner.temp/, "github.workspace")
        if (field == "upload-retention" && upload) sub(/retention-days: 7/, "retention-days: 3")
        if (field == "entitlement-loop") sub(/disable-library-validation; do/, "disable-library-validation extra; do")
        if (field == "runtime-url") sub(/https:\/\/builds.dotnet.microsoft.com\/dotnet\/Runtime\/9.0.7\//, "https://invalid.example/")
        if (field == "runtime-sha" && /expected_sha=/ && length($0) > 100) sub(/expected_sha=.*/, "expected_sha=deadbeef")
        if (field == "runtime-dir") sub(/couchcoop-dotnet-9.0.7/, "couchcoop-dotnet-removed")
        if (field == "runtime-count" && /test "\$#" -eq 1/) sub(/-eq 1/, "-ge 1")
        if (field == "runtime-hostfxr") sub(/libhostfxr.dylib/, "removed.dylib")
        if (field == "runtime-export" && /GITHUB_ENV/) sub(/COUCHCOOP_GODOT_DOTNET_ROOT=/, "REMOVED_ROOT=")
        if (field == "runtime-checksum") sub(/shasum -a 512/, "shasum -a 256")
        if (field == "runtime-order" && /Install the game/) {
          print "      - name: Intervening step"
          print "        timeout-minutes: 1"
          print "        run: true"
        }
        if ((field == "stock-dotnet-root" && stock) || (field == "hardened-dotnet-root" && hardened))
          sub(/--dotnet-root "\$COUCHCOOP_GODOT_DOTNET_ROOT" /, "")
        if ((field == "stock-expect-framework" && stock) || (field == "hardened-expect-framework" && hardened))
          sub(/--expect-framework .*/, "")
        if (field == "private-facts" && /ls "\$COUCHCOOP_GODOT_DOTNET_ROOT/) next
      }
      { print }
      selected && field == "job-dotnet-root" && /^    runs-on:/ {
        print "    env:"
        print "      DOTNET_ROOT: /tmp/forbidden-runtime"
      }
    ' "$workflow" > "$tmp/$job-$field.yml"
    case "$field" in
      build-id) expected="$job must expose the fixture build outcome" ;;
      stock-id) expected="$job must expose the stock fixture outcome" ;;
      hardened-condition) expected="$job hardened fixture must run after a stock failure" ;;
      stock-out) expected="$job stock fixture must include: --out" ;;
      hardened-out) expected="$job hardened fixture must include: --out" ;;
      slice-facts) expected="$job stock fixture must include: for arch" ;;
      upload-*) expected="$job fixture upload must include:" ;;
      entitlement-loop) expected="both Mac jobs must verify the game's four entitlement keys" ;;
      runtime-order) expected="$job private runtime install must follow the Godot download" ;;
      runtime-*) expected="$job private runtime must include:" ;;
      stock-dotnet-root|stock-expect-framework) expected="$job stock fixture must include: --dotnet-root" ;;
      hardened-dotnet-root|hardened-expect-framework) expected="$job hardened fixture must include: --dotnet-root" ;;
      private-facts) expected="$job stock fixture must record the private runtime versions" ;;
      job-dotnet-root) expected="workflow must not set job-wide DOTNET_ROOT" ;;
    esac
    expect_reject "$job-$field" "$tmp/$job-$field.yml" "$expected"
  done
done

cp "$root/tests/CouchCoop.MacOs.GodotHarmonyFixture/project.godot" \
  "$fixture_root/tests/CouchCoop.MacOs.GodotHarmonyFixture/project.godot"
for mutation in extra-key false-value; do
  python3 - "$root/tests/CouchCoop.MacOs.GodotHarmonyFixture/hardened-runtime.entitlements.plist" \
    "$fixture_root/tests/CouchCoop.MacOs.GodotHarmonyFixture/hardened-runtime.entitlements.plist" "$mutation" <<'PYPLIST'
import plistlib
import sys
with open(sys.argv[1], "rb") as source:
    entitlements = plistlib.load(source)
if sys.argv[3] == "extra-key":
    entitlements["com.apple.security.cs.disable-executable-page-protection"] = True
else:
    entitlements["com.apple.security.cs.allow-jit"] = False
with open(sys.argv[2], "wb") as target:
    plistlib.dump(entitlements, target)
PYPLIST
  if output="$(COUCHCOOP_VALIDATE_REPO_ROOT="$fixture_root" COUCHCOOP_WORKFLOW_PATH="$workflow" bash "$validator" 2>&1)"; then
    echo "expected $mutation entitlement fixture to fail" >&2
    exit 1
  fi
  grep -Fq "Godot hardened-runtime fixture must use exactly the game's four true entitlements" <<< "$output" || {
    echo "missing $mutation entitlement diagnostic: $output" >&2
    exit 1
  }
done

sed 's/needs: \[policy, macos-capture\]/needs: policy/' "$workflow" > "$tmp/snapshot-no-capture.yml"
expect_reject snapshot-no-capture "$tmp/snapshot-no-capture.yml" \
  "Linux snapshot job must include: needs: [policy, macos-capture]"

sed '/name: Upload the macOS capture with checksums/,/retention-days: 1/d' \
  "$workflow" > "$tmp/no-capture-upload.yml"
expect_reject no-capture-upload "$tmp/no-capture-upload.yml" \
  "workflow must have exactly two synthetic uploads, two Godot fixture uploads, one macOS capture upload and one Linux snapshot upload"

sed 's/ || inputs.run_intel == true//' "$workflow" > "$tmp/snapshot-toggle.yml"
expect_reject snapshot-toggle "$tmp/snapshot-toggle.yml" \
  "Linux snapshot job must include: if:"

sed 's/wasm32-unknown-unknown x86_64-pc-windows-gnullvm/wasm32-unknown-unknown/' \
  "$workflow" > "$tmp/snapshot-target.yml"
expect_reject snapshot-target "$tmp/snapshot-target.yml" \
  "Linux snapshot job must include: rustup target add"

sed 's#path: sources/sts2-couch-coop/dist/couchcoop-snapshot-\*.zip#path: sources/sts2-couch-coop/dist/*#' \
  "$workflow" > "$tmp/snapshot-upload.yml"
expect_reject snapshot-upload "$tmp/snapshot-upload.yml" \
  "Linux snapshot job must include: path: sources/sts2-couch-coop/dist/couchcoop-snapshot-*.zip"

cp "$workflow" "$tmp/real.yml"
printf '\n# %s\n' "COUCHCOOP_E2E_"'REAL_URL' >> "$tmp/real.yml"
expect_reject real-mode "$tmp/real.yml" "real-server URL must never enter Actions"

cp "$workflow" "$tmp/fixture.yml"
printf '\n# %s\n' "macos-"'fixture' >> "$tmp/fixture.yml"
expect_reject fixture "$tmp/fixture.yml" "obsolete fixture/Steam identifier"

cp "$workflow" "$tmp/artifact.yml"
sed 's#path: sources/sts2-couch-coop/.ci-artifacts/iphone-webkit#path: ../outside#' \
  "$workflow" > "$tmp/artifact.yml"
expect_reject artifact "$tmp/artifact.yml" "artifact upload path must be the reviewed"

cp "$workflow" "$tmp/godot-sha.yml"
sed '0,/f00ee565e9d3682584117ef8865f5ff6d8f571fbf2733075ee06b9e0953261b8/s//deadbeef/' \
  "$workflow" > "$tmp/godot-sha.yml"
expect_reject godot-sha "$tmp/godot-sha.yml" "both Mac jobs must verify the pinned Godot .NET SHA-256"

cp "$workflow" "$tmp/godot-fixture.yml"
sed '0,/--godot-harmony-fixture/s//--removed-godot-fixture/' "$workflow" > "$tmp/godot-fixture.yml"
expect_reject godot-fixture "$tmp/godot-fixture.yml" "both Mac jobs must run stock and ad-hoc-hardened"

cp "$workflow" "$tmp/godot-config.yml"
sed '0,/fixture_bin="\$fixture_stage\/\.godot\/mono\/temp\/bin\/Debug"/s//fixture_bin="\$fixture_stage\/.godot\/mono\/temp\/bin\/Release"/' \
  "$workflow" > "$tmp/godot-config.yml"
expect_reject godot-config "$tmp/godot-config.yml" "both Mac jobs must stage the Debug fixture"

cp "$workflow" "$tmp/metadata.yml"
sed '0,/-p:CouchCoopBetaTargetsMode=metadata -p:Sts2GameApi=v111/s//-p:CouchCoopBetaTargetsMode=metadata -p:Sts2GameApi=removed/' "$workflow" > "$tmp/metadata.yml"
expect_reject metadata "$tmp/metadata.yml" "public-beta metadata guards must use API v111"
sed '0,/-p:CouchCoopBetaTargetsMode=metadata -p:Sts2GameApi=v113/s//-p:CouchCoopBetaTargetsMode=metadata -p:Sts2GameApi=removed/' \
  "$workflow" > "$tmp/metadata-v113.yml"
expect_reject metadata-v113 "$tmp/metadata-v113.yml" "beta-v113 metadata guards must use API v113"

cp "$workflow" "$tmp/intel-simulator.yml"
printf '\n# %s\n' 'iphone-safari-intel' >> "$tmp/intel-simulator.yml"
expect_reject intel-simulator "$tmp/intel-simulator.yml" "Intel must not stage or upload iPhone Simulator artifacts"

cp "$workflow" "$tmp/skipped-simulator.yml"
sed "0,/steps\.iphone_safari_contract\.outcome != 'skipped'/s//steps.iphone_safari_contract.outcome == 'success'/" \
  "$workflow" > "$tmp/skipped-simulator.yml"
expect_reject skipped-simulator "$tmp/skipped-simulator.yml" "ARM artifacts must not be validated when their producer was skipped"

cp "$workflow" "$tmp/blocking-simulator.yml"
sed '/id: iphone_safari_contract$/{n;/continue-on-error: true/d;}' "$workflow" > "$tmp/blocking-simulator.yml"
expect_reject blocking-simulator "$tmp/blocking-simulator.yml" "the ARM Simulator contract must stay advisory"

cp "$workflow" "$tmp/silent-simulator.yml"
sed "s/steps\.iphone_safari_contract\.outcome == 'failure'/steps.iphone_safari_contract.outcome == 'never'/" \
  "$workflow" > "$tmp/silent-simulator.yml"
expect_reject silent-simulator "$tmp/silent-simulator.yml" "an advisory Simulator failure must raise a visible warning"

cp "$workflow" "$tmp/simulator-api-lane.yml"
sed '0,/-p:Sts2GameApi=v111 -p:CouchCoopBuildToLocalMods=false --/s//-p:CouchCoopBuildToLocalMods=false --/' \
  "$workflow" > "$tmp/simulator-api-lane.yml"
expect_reject simulator-api-lane "$tmp/simulator-api-lane.yml" "the ARM Simulator harness must preserve its verified public-beta API lane"

cp "$workflow" "$tmp/field-profile.yml"
sed '0,/\.ci-artifacts\/iphone-webkit\/field-repro/s//.ci-artifacts\/iphone-webkit\/removed/' \
  "$workflow" > "$tmp/field-profile.yml"
expect_reject field-profile "$tmp/field-profile.yml" "field-reproduction WebKit profile validation is missing"

cp "$workflow" "$tmp/retention.yml"
sed '0,/retention-days: 3/s//retention-days: 4/' "$workflow" > "$tmp/retention.yml"
expect_reject retention "$tmp/retention.yml" "both synthetic artifact uploads must retain data for three days"

sed '0,/@[0-9a-f]\{40\}/s//@main/' "$workflow" > "$tmp/unpinned-action.yml"
expect_reject unpinned-action "$tmp/unpinned-action.yml" "every workflow action must be pinned to a full commit SHA"

cp "$workflow" "$tmp/timeout.yml"
sed '/name: Check workflow policy/{n;/timeout-minutes:/d;}' "$workflow" > "$tmp/timeout.yml"
expect_reject timeout "$tmp/timeout.yml" "named workflow steps without"

sed 's#harness_err="$artifact_dir/iphone-safari-host.log"#harness_err="$RUNNER_TEMP/host.err"#' \
  "$workflow" > "$tmp/host-log.yml"
expect_reject host-log "$tmp/host-log.yml" "ARM Simulator must stage the full synthetic host stderr log"

sed '/sed -E.*visit=.*redacted/d' "$workflow" > "$tmp/unredacted-host-log.yml"
expect_reject unredacted-host-log "$tmp/unredacted-host-log.yml" \
  "ARM Simulator must redact visit identifiers after stopping the host"

sed "s/always() && steps.validate_arm_artifacts.outcome/success() \&\& steps.validate_arm_artifacts.outcome/" \
  "$workflow" > "$tmp/upload-on-success.yml"
expect_reject upload-on-success "$tmp/upload-on-success.yml" \
  "ARM Simulator upload must run after a failed contract when artifact validation succeeds"

echo "macOS/iPhone workflow policy tests passed"
