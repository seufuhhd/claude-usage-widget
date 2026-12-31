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

test('falls back to the session’s figures when the app’s tool is missing', async ($, on) => {
  const clock = mock.clock(on)
  const pushed: any[] = []
  on('session.start', (_, e) => ({ cwd: e.cwd }))
  on('mcp.call', () => {
    throw new Error('no such server')
  })
  on('session.usage', () => ({
    value: { startedAt: 0, context: {}, rateLimits: [{ kind: 'seven_day', percentUsed: 40 }] } as any,
  }))
  on('process.run', (_, e: any) => {
    pushed.push(JSON.parse(e.init?.stdin ?? e.stdin))
    return { value: ran }
  })

  await $.session.start({ cwd: '/', surface: 'terminal', isInteractive: true })
  await clock.advance(2000)

  expect(pushed[0].weekly.percent).toBe(40)
  expect(pushed[0].fiveHour).toBe(undefined)
})
