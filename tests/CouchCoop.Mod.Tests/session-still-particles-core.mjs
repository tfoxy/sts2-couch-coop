// Exercise the actual client core with the profile and first settings records served by the mod test.
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { pathToFileURL } from 'node:url'

const pkg = resolve(process.argv[2])
const { default: init, Session } = await import(pathToFileURL(resolve(pkg, 'couch_client_core_wasm.js')))
await init({ module_or_path: readFileSync(resolve(pkg, 'couch_client_core_wasm_bg.wasm')) })
const { profile, alone, shared } = JSON.parse(readFileSync(0, 'utf8'))

const key = 'still_particles'
for (const device of ['computer', 'phone']) {
  for (const [saved, record, send, effective] of [
    [{}, alone, {}, false],
    [{ [key]: true }, alone, { [key]: true }, true],
    [{ [key]: true }, shared, {}, false],
  ]) {
    const core = new Session()
    try {
      const call = (method, input) => {
        const reply = JSON.parse(core.call(method, JSON.stringify(input)))
        assert.equal(reply.ok, true, JSON.stringify(reply))
        return reply
      }
      const start = call('profile_start', { viewGeneration: 1, text: profile, minor: 1, platform: 'native', device, saved })
      assert.equal(start.state.effective[key], true)
      const reply = call('host_settings', record)
      assert.deepEqual(reply.send, send)
      assert.equal(reply.state.effective[key], effective)
      assert.equal(reply.state.saved[key], effective)
      assert.ok(reply.state.visible_keys.includes(key))
    } finally {
      core.free()
    }
  }
}
console.log('Still particles client core: 6 cases passed (computer/phone, defaults, stored wishes, inUse)')
