import { expect, mock, test } from 'claude-code/testing'

const PLAN = {
  plan: {
    status: 'ok',
    windows: [
      { label: '5-hour limit', percentUsed: 2, resetsAt: '2026-12-31T21:30:00.000Z' },
      { label: 'Weekly · all models', percentUsed: 55, resetsAt: '2027-01-01T12:00:00.000Z' },
      { label: 'Weekly · Opus', percentUsed: 12 },
    ],
  },
}

const ran = { exitCode: 0, stdout: '', stderr: '', isStdoutTruncated: false, isStderrTruncated: false }

test('pushes the app’s live limits, then again on the timer', async ($, on) => {
  const clock = mock.clock(on, { now: Date.parse('2026-12-31T17:00:00Z') })
  const pushed: any[] = []
  on('session.start', (_, e) => ({ cwd: e.cwd }))
  on('env.get', () => ({ value: undefined }))
  on('mcp.call', () => ({
    value: { isError: false, content: [{ type: 'text', text: JSON.stringify(PLAN) }] },
  }))
  on('process.run', (_, e: any) => {
    pushed.push({ argv: e.argv, data: JSON.parse(e.init?.stdin ?? e.stdin) })
    return { value: ran }
  })

  await $.session.start({ cwd: '/', surface: 'desktop', isInteractive: false })
  await clock.advance(2000)

  expect(pushed.length).toBe(1)
  expect(pushed[0].argv[1]).toBe('--push')
  expect(pushed[0].data.fiveHour.percent).toBe(2)
  expect(pushed[0].data.weekly.percent).toBe(55)
  expect(pushed[0].data.others.length).toBe(1)

  await clock.advance(80_000)
  expect(pushed.length).toBe(1)
  await clock.advance(10_000)
  expect(pushed.length).toBe(2)
})

test('in a terminal: reports the session at once, and its numbers after a response', async ($, on) => {
  const clock = mock.clock(on)
  const pushed: any[] = []
  const limits = [{ kind: 'seven_day', percentUsed: 40 }]
  on('session.start', (_, e) => ({ cwd: e.cwd }))
  on('session.measure', (_, e) => ({ changed: e.changed }))
  on('env.get', () => ({ value: undefined }))
  on('mcp.call', () => {
    throw new Error('no such server')
  })
  on('session.usage', () => ({ value: { startedAt: 0, context: {}, rateLimits: limits } as any }))
  on('process.run', (_, e: any) => {
    pushed.push(JSON.parse(e.init?.stdin ?? e.stdin))
    return { value: ran }
  })

  await $.session.start({ cwd: '/', surface: 'terminal', isInteractive: true })
  await clock.advance(2000)
  expect(JSON.stringify(pushed)).toBe('[{}]')

  await ($ as any).session.measure({ context: {}, rateLimits: limits, changed: ['rateLimits'] })
  await clock.advance(10)
  expect(pushed[1].weekly.percent).toBe(40)
  expect(pushed[1].fiveHour).toBe(undefined)

  // Nothing new since: only a sign of life, not the same numbers with a new time.
  await clock.advance(90_000)
  expect(JSON.stringify(pushed[2])).toBe('{}')
})

test('keeps quiet when the widget itself is asking', async ($, on) => {
  const clock = mock.clock(on)
  let runs = 0
  on('session.start', (_, e) => ({ cwd: e.cwd }))
  on('env.get', () => ({ value: '1' }))
  on('process.run', () => {
    runs++
    return { value: ran }
  })

  await $.session.start({ cwd: '/', surface: null, isInteractive: false })
  await clock.advance(200_000)
  expect(runs).toBe(0)
})
