function buildLaunchArguments(gameId) {
  return `--game-id=${normalizeLaunchGameId(gameId)}`
}

function parseLaunchArguments(argumentsText) {
  const tokens = tokenizeLaunchArguments(argumentsText)
  const startIndex = tokens.findIndex((token) => {
    const key = normalizeLaunchArgumentKey(token).toLowerCase()
    return key === '--game-id' || key.startsWith('--game-id=')
  })
  const launchTokens = startIndex >= 0 ? tokens.slice(startIndex) : tokens
  let gameId = ''
  let legacyQuoted = false
  let rawGameId = ''
  for (let index = 0; index < launchTokens.length; index++) {
    const token = launchTokens[index]
    const key = normalizeLaunchArgumentKey(token)
    let value = ''
    if (key.toLowerCase().startsWith('--game-id=')) {
      value = key.slice('--game-id='.length)
    } else if (key.toLowerCase() === '--game-id') {
      if (index + 1 >= launchTokens.length) {
        const error = new Error('Missing value for --game-id')
        error.code = 'MissingGameIdArgument'
        throw error
      }
      index++
      value = launchTokens[index]
    } else {
      const error = new Error(`Unexpected launch argument: ${token}`)
      error.code = 'MalformedGameIdArgument'
      throw error
    }
    if (gameId) {
      const error = new Error('Duplicate --game-id argument')
      error.code = 'DuplicateGameIdArgument'
      throw error
    }
    rawGameId = value
    legacyQuoted = isOuterQuoted(value)
    gameId = normalizeLaunchGameId(value)
  }
  if (!gameId) {
    const error = new Error('Missing --game-id argument')
    error.code = 'MissingGameIdArgument'
    throw error
  }
  return {
    game_id: gameId,
    raw_game_id: rawGameId,
    legacy_quoted_game_id_normalized: legacyQuoted && rawGameId !== gameId
  }
}

function normalizeLaunchArgumentKey(value) {
  const text = String(value || '').trim()
  return isOuterQuoted(text) ? text.slice(1, -1).trim() : text
}

function normalizeLaunchGameId(value) {
  const unquoted = unquoteLaunchValue(value)
  const compact = unquoted.replace(/^\{|\}$/g, '').replace(/-/g, '').toLowerCase()
  if (!/^[0-9a-f]{32}$/.test(compact)) {
    const error = new Error(`Malformed game ID: ${value || '<empty>'}`)
    error.code = value ? 'MalformedGameIdArgument' : 'MissingGameIdArgument'
    throw error
  }
  return `${compact.slice(0, 8)}-${compact.slice(8, 12)}-${compact.slice(12, 16)}-${compact.slice(16, 20)}-${compact.slice(20)}`
}

function unquoteLaunchValue(value) {
  const trimmed = String(value || '').trim()
  if (!trimmed) return ''
  if (isOuterQuoted(trimmed)) return trimmed.slice(1, -1).trim()
  if (trimmed.startsWith("'") || trimmed.endsWith("'") || trimmed.startsWith('"') || trimmed.endsWith('"')) {
    const error = new Error(`Unmatched quote in game ID: ${value}`)
    error.code = 'MalformedGameIdArgument'
    throw error
  }
  return trimmed
}

function isOuterQuoted(value) {
  const text = String(value || '').trim()
  return text.length >= 2 &&
    ((text.startsWith("'") && text.endsWith("'")) ||
      (text.startsWith('"') && text.endsWith('"')))
}

function tokenizeLaunchArguments(argumentsText) {
  const tokens = []
  let current = ''
  let inDoubleQuotes = false
  for (const char of String(argumentsText || '')) {
    if (char === '"') {
      current += char
      inDoubleQuotes = !inDoubleQuotes
      continue
    }
    if (/\s/.test(char) && !inDoubleQuotes) {
      if (current) {
        tokens.push(current)
        current = ''
      }
      continue
    }
    current += char
  }
  if (inDoubleQuotes) {
    const error = new Error('Unmatched quote in launch arguments')
    error.code = 'MalformedGameIdArgument'
    throw error
  }
  if (current) tokens.push(current)
  return tokens
}

module.exports = { parseLaunchArguments, buildLaunchArguments, normalizeLaunchGameId }
