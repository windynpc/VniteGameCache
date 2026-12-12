const crypto = require('crypto')
const path = require('path')
const os = require('os')
const fs = require('fs')
const { spawn } = require('child_process')
const pluginState = require('./state')

const { log } = require('./logs')

async function launchWrapper(payload) {
  if (!pluginState.apiRef) {
    throw new Error('Plugin is not activated')
  }

  const wrapperPath =
    payload.wrapper_launcher_path ||
    (await pluginState.apiRef.PluginDB.getValue('wrapperLauncherPath', '')) ||
    process.env.VGC_WRAPPER_PATH
  const agentPath =
    payload.agent_stub_path ||
    (await pluginState.apiRef.PluginDB.getValue('agentStubPath', '')) ||
    process.env.VGC_AGENT_PATH
  const executablePath =
    payload.executable_path ||
    (await pluginState.apiRef.PluginDB.getValue('testExecutablePath', ''))
  const workingDirectory =
    payload.working_directory ||
    (await pluginState.apiRef.PluginDB.getValue('testWorkingDirectory', ''))
  const rawArguments =
    payload.test_arguments_raw ||
    (await pluginState.apiRef.PluginDB.getValue('testArgumentsRaw', ''))

  if (!wrapperPath) throw new Error('Wrapper Launcher path is not configured')
  if (!agentPath) throw new Error('Agent Stub path is not configured')
  if (!executablePath) throw new Error('Test executable path is not configured')
  if (!workingDirectory) throw new Error('Test working directory is not configured')

  const request = {
    protocol_version: 1,
    request_id: payload.request_id || crypto.randomUUID(),
    game_id: payload.game_id || 'phase2.5-real-vnite-validation',
    timestamp_utc: new Date().toISOString(),
    executable_path: executablePath,
    arguments: Array.isArray(payload.arguments) ? payload.arguments : parseWindowsArgs(rawArguments),
    working_directory: workingDirectory,
    environment: payload.environment || {},
    additional_process_names: Array.isArray(payload.additional_process_names)
      ? payload.additional_process_names
      : []
  }

  const requestPath = path.join(os.tmpdir(), `vgc-launch-${request.request_id}.json`)
  fs.writeFileSync(requestPath, JSON.stringify(request), 'utf8')
  await log('wrapper_starting', { request_id: request.request_id, wrapper_path: wrapperPath, agent_path: agentPath })

  const args = ['--request-file', requestPath, '--agent-path', agentPath]
  const child = spawn(resolveExecutable(wrapperPath), buildWrapperArgs(wrapperPath, args), {
    windowsHide: true,
    stdio: ['ignore', 'pipe', 'pipe']
  })

  const stdout = []
  const stderr = []
  child.stdout.on('data', (data) => stdout.push(data.toString('utf8')))
  child.stderr.on('data', (data) => stderr.push(data.toString('utf8')))

  const exitCode = await new Promise((resolve, reject) => {
    child.on('error', reject)
    child.on('exit', (code) => resolve(code))
  })

  const output = stdout.join('').trim().split(/\r?\n/).filter(Boolean).at(-1)
  const result = {
    exit_code: exitCode,
    stdout: stdout.join(''),
    stderr: stderr.join(''),
    result: output ? JSON.parse(output) : null,
    request: request,
    timestamp_utc: new Date().toISOString()
  }
  await log('wrapper_finished', { request_id: request.request_id, exit_code: exitCode, success: result.result?.success })
  return result
}

function resolveExecutable(wrapperPath) {
  return wrapperPath.toLowerCase().endsWith('.dll') ? 'dotnet' : wrapperPath
}

function buildWrapperArgs(wrapperPath, args) {
  return wrapperPath.toLowerCase().endsWith('.dll') ? [wrapperPath, ...args] : args
}

function parseWindowsArgs(input) {
  if (!input || !input.trim()) return []
  const args = []
  let current = ''
  let inQuotes = false
  for (let index = 0; index < input.length; index++) {
    const char = input[index]
    if (char === '"') {
      inQuotes = !inQuotes
      continue
    }
    if (/\s/.test(char) && !inQuotes) {
      if (current.length > 0) {
        args.push(current)
        current = ''
      }
      continue
    }
    current += char
  }
  if (current.length > 0) args.push(current)
  return args
}

module.exports = { launchWrapper, resolveExecutable, buildWrapperArgs }
