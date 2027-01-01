import type { EngineInterface, Register } from 'claude-code'

const REFRESH_MS = 90 * 1000
const FIRST_READ_MS = 1500

type Limit = { label: string; percent: number; resetsAt?: string }
type Reading = { fiveHour?: Limit; weekly?: Limit; others: Limit[] }
type PlanWindow = { label: string; percentUsed: number; resetsAt?: string }

const toLimit = (w: PlanWindow): Limit => ({
  label: w.label,
  percent: w.percentUsed,
  resetsAt: w.resetsAt,
})

/** The account's live limits, from the desktop app's own usage tool. Costs no usage. */
async function readFromApp($: EngineInterface): Promise<Reading | undefined> {
  const result = await $.mcp.call('ccd_session_mgmt', 'get_usage', {})
  if (result.isError) return undefined

  const last = result.content[result.content.length - 1]
  const data = (result.structuredContent ??
    (last?.type === 'text' ? JSON.parse(last.text ?? 'null') : undefined)) as
    | { plan?: { status?: string; windows?: PlanWindow[] } }
    | undefined
  if (data?.plan?.status !== 'ok') return undefined

  const windows = data.plan.windows ?? []
  const fiveHour = windows.find(w => /^5-hour/i.test(w.label))
  const weekly =
    windows.find(w => /^weekly.*all models/i.test(w.label)) ??
    windows.find(w => /^weekly/i.test(w.label))

  return {
    fiveHour: fiveHour && toLimit(fiveHour),
    weekly: weekly && toLimit(weekly),
    others: windows.filter(w => w !== fiveHour && w !== weekly).map(toLimit),
  }
}

/** What this session's last response reported: the fallback when the app's tool is not there. */
async function readFromSession($: EngineInterface): Promise<Reading> {
  const { rateLimits } = await $.session.usage()
  const pick = (kind: string, label: string): Limit | undefined => {
    const found = rateLimits.find(r => r.kind === kind)
    return found && { label, percent: found.percentUsed, resetsAt: found.resetsAt }
  }
  return {
    fiveHour: pick('five_hour', '5-hour limit'),
    weekly: pick('seven_day', 'Weekly limit'),
    others: [],
  }
}

let isRefreshing = false
let hasAnswered = false // this session had a response, and with it new numbers, since they were last passed on

async function refresh($: EngineInterface): Promise<void> {
  if (isRefreshing) return
  isRefreshing = true
  try {
    // The widget asks Claude Code itself now and then. That is not a session to report.
    if (await $.env.get('USAGE_TASKBAR_ASKING')) return

    // Claude Desktop knows the limits at any time. A session in a terminal knows what its last response said: passed on
    // once, as old numbers must not look new.
    let reading = await readFromApp($).catch(() => undefined)
    if (!reading && hasAnswered) reading = await readFromSession($)
    hasAnswered = false

    // The program stores the numbers, notes that this session is there, and starts the widget if it is not up yet.
    const updatedAt = new Date(await $.clock.now()).toISOString()
    const hasLimits = reading?.fiveHour || reading?.weekly
    const ran = await $.process.run(
      [`${$.plugin.root}/widget/UsageTaskbar.exe`, '--push'],
      { stdin: JSON.stringify(hasLimits ? { updatedAt, ...reading } : {}), timeoutMs: 15_000 },
    )
    if (ran.exitCode !== 0) $.ui.log(`the widget refused a reading (exit ${ran.exitCode})`)
  } catch (error) {
    $.ui.log(`could not update the taskbar widget: ${String(error)}`)
  } finally {
    isRefreshing = false
  }
}

export const register: Register = on => {
  on('session.start', ($, e, next) => {
    $.clock.after(FIRST_READ_MS, () => void refresh($))
    $.clock.every(REFRESH_MS, () => void refresh($))
    return next(e)
  })

  on('session.measure', ($, e, next) => {
    if (e.rateLimits.length > 0) hasAnswered = true
    if (e.changed.includes('rateLimits')) $.clock.after(1, () => void refresh($))
    return next(e)
  })
}
