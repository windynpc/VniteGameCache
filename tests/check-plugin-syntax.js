const { execFileSync } = require('child_process')
const fs = require('fs')
const path = require('path')

const pluginRoot = path.resolve(__dirname, '..', 'src', 'VniteGameCache.Plugin')
const files = [
  path.join(pluginRoot, 'index.js'),
  path.join(pluginRoot, 'per-game-wrapper-migration.js')
]

function collectJs(dir) {
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name)
    if (entry.isDirectory()) {
      collectJs(full)
    } else if (entry.isFile() && entry.name.endsWith('.js')) {
      files.push(full)
    }
  }
}

const libRoot = path.join(pluginRoot, 'lib')
if (!fs.existsSync(libRoot)) {
  throw new Error(`Missing plugin lib directory: ${libRoot}`)
}
const beforeLibCount = files.length
collectJs(libRoot)
const libCount = files.length - beforeLibCount
if (libCount === 0) {
  throw new Error(`No JavaScript modules found under ${libRoot}`)
}

for (const file of files) {
  execFileSync(process.execPath, ['--check', file], { stdio: 'inherit' })
}

console.log(`Plugin syntax check passed (${files.length} files, including ${libCount} lib modules).`)
