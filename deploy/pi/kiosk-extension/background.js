// The kiosk browser's side of "open a website over the panel". The panel asks for a site
// (hearth-ui's kiosk.ts, relayed by page.js); it opens in a tab of its own, so the panel keeps
// running underneath (music, the live connection) and closing the tab shows it again.

const PANEL = 'http://localhost:8080/?speaker'
const HOUR_MS = 60 * 60_000
// A site that signs people out after a while unused is visited this often, so the panel stays signed in.
const VISIT_EVERY_MS = 3 * 24 * HOUR_MS

function isPanel(url) {
  try {
    const { protocol, hostname } = new URL(url)
    return protocol === 'http:' && (hostname === 'localhost' || hostname === '127.0.0.1')
  } catch {
    return false
  }
}

function isSite(url) {
  try {
    return new URL(url).protocol === 'https:'
  } catch {
    return false
  }
}

async function open(url, panelTab) {
  await chrome.storage.session.set({ panelTab: panelTab.id })
  await chrome.storage.local.set({ site: url, visitedAt: Date.now() })
  await chrome.tabs.create({ url, openerTabId: panelTab.id })
}

async function back(tab) {
  const { panelTab } = await chrome.storage.session.get('panelTab')
  const panel = panelTab === undefined ? undefined : await chrome.tabs.get(panelTab).catch(() => undefined)
  if (panel && panel.id !== tab.id) {
    await chrome.tabs.update(panel.id, { active: true })
    await chrome.tabs.remove(tab.id)
  } else {
    // No panel underneath (the browser restarted on this page): go to it.
    await chrome.tabs.update(tab.id, { url: PANEL })
  }
}

chrome.runtime.onMessage.addListener((message, sender) => {
  if (!sender.tab) return
  if (message.kind === 'open' && isPanel(sender.url) && isSite(message.url)) void open(message.url, sender.tab)
  if (message.kind === 'back' && !isPanel(sender.url)) void back(sender.tab)
})

// Opens the site unseen for half a minute, which is what renews its sign-in.
async function visit() {
  const { site, visitedAt } = await chrome.storage.local.get(['site', 'visitedAt'])
  if (!site || Date.now() - (visitedAt ?? 0) < VISIT_EVERY_MS) return
  await chrome.storage.local.set({ visitedAt: Date.now() })
  const tab = await chrome.tabs.create({ url: site, active: false })
  await chrome.alarms.create(`close:${tab.id}`, { delayInMinutes: 0.5 })
}

chrome.alarms.onAlarm.addListener((alarm) => {
  if (alarm.name === 'visit') void visit()
  else if (alarm.name.startsWith('close:')) void chrome.tabs.remove(Number(alarm.name.slice(6))).catch(() => {})
})

// Alarms can be lost when the browser restarts, so the hourly check is set again each time it starts.
function schedule() {
  void chrome.alarms.create('visit', { delayInMinutes: 5, periodInMinutes: 60 })
}
chrome.runtime.onInstalled.addListener(schedule)
chrome.runtime.onStartup.addListener(schedule)
