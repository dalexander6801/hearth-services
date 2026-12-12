// Runs in every page the kiosk browser shows.
// On the panel it says the kiosk can open websites and passes the panel's requests on.
// On any other page it adds what a wall panel lacks: a way back, a touch keyboard, and a return
// to the panel once nobody has touched the page for a while.

const onPanel =
  location.protocol === 'http:' && (location.hostname === 'localhost' || location.hostname === '127.0.0.1')

const IDLE_AFTER_MS = 2 * 60_000
const LETTERS = ['1234567890', 'qwertyuiop', 'asdfghjkl', 'zxcvbnm']
const SYMBOLS = ['1234567890', '@#$%&*-+()', '!"\':;/?_=', ',<>[]{}~^']
// Inputs the keyboard types into; checkboxes, dates, files and the like are left to the page.
const TYPED = ['text', 'email', 'password', 'search', 'tel', 'url', 'number']

const CSS = `
  :host { all: initial; }
  * { box-sizing: border-box; font-family: system-ui, sans-serif; -webkit-tap-highlight-color: transparent; }
  button {
    border: 0; margin: 0; color: #f4efe7; background: #3a3531; border-radius: 14px;
    font-size: 28px; font-weight: 600; min-height: 68px; touch-action: manipulation;
  }
  button:active { background: #57504a; }
  .back {
    position: fixed; left: 20px; bottom: 20px; z-index: 2147483647;
    padding: 0 28px; min-height: 72px; font-size: 24px; background: #1c1a18;
    box-shadow: 0 6px 24px #0008, inset 0 0 0 1px #ffffff26;
  }
  .board {
    position: fixed; left: 0; right: 0; bottom: 0; z-index: 2147483647;
    display: none; flex-direction: column; gap: 8px; padding: 12px 12px 16px;
    background: #1c1a18; box-shadow: 0 -6px 24px #0008;
  }
  .typing .board { display: flex; }
  .typing .back { display: none; }
  .row { display: flex; justify-content: center; gap: 8px; }
  .row button { flex: 0 1 96px; }
  .row button.wide { flex-basis: 170px; font-size: 22px; }
  .row button.space { flex: 1 1 auto; max-width: 620px; }
  .row button.on { background: #f4efe7; color: #1c1a18; }
`

function start() {
  const host = document.createElement('div')
  const root = host.attachShadow({ mode: 'closed' })
  // A constructed sheet: the page's own content security policy has no say over it.
  const sheet = new CSSStyleSheet()
  sheet.replaceSync(CSS)
  root.adoptedStyleSheets = [sheet]
  const wrap = document.createElement('div')
  root.append(wrap)

  const leave = () => void chrome.runtime.sendMessage({ kind: 'back' })

  const back = button('‹ Panel', leave)
  back.className = 'back'
  const board = document.createElement('div')
  board.className = 'board'
  wrap.append(back, board)
  // Beside <body>, not in it, so moving the page out from under the keyboard does not move these.
  document.documentElement.append(host)

  // A touch on a key must not take the focus away from the field being typed into.
  wrap.addEventListener('pointerdown', (event) => event.preventDefault())
  wrap.addEventListener('mousedown', (event) => event.preventDefault())

  let field = null
  let shift = false
  let symbols = false

  function button(label, onPress) {
    const element = document.createElement('button')
    element.type = 'button'
    element.textContent = label
    element.addEventListener('click', onPress)
    return element
  }

  function key(label, onPress, className) {
    const element = button(label, onPress)
    if (className) element.className = className
    return element
  }

  function type(text) {
    // The browser's own insert: it respects the selection and tells the page, as real typing would.
    document.execCommand('insertText', false, text)
    if (shift) {
      shift = false
      draw()
    }
  }

  function enter() {
    if (!field) return
    if (field.tagName === 'TEXTAREA' || field.isContentEditable) return void document.execCommand('insertLineBreak')
    const pressed = field.dispatchEvent(
      new KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', bubbles: true, cancelable: true }),
    )
    if (pressed && field.form) field.form.requestSubmit()
  }

  function draw() {
    const rows = (symbols ? SYMBOLS : LETTERS).map((row) => {
      const element = document.createElement('div')
      element.className = 'row'
      for (const char of row) {
        const shown = shift && !symbols ? char.toUpperCase() : char
        element.append(key(shown, () => type(shown)))
      }
      return element
    })
    if (!symbols) {
      rows[3].prepend(key('Shift', () => ((shift = !shift), draw()), shift ? 'wide on' : 'wide'))
    }
    rows[3].append(key('Delete', () => document.execCommand('delete'), 'wide'))

    const last = document.createElement('div')
    last.className = 'row'
    last.append(
      key(symbols ? 'abc' : '#+=', () => ((symbols = !symbols), draw()), 'wide'),
      key('@', () => type('@')),
      key('space', () => type(' '), 'space'),
      key('.', () => type('.')),
      key('Enter', enter, 'wide'),
      key('Hide', () => field?.blur(), 'wide'),
    )
    board.replaceChildren(...rows, last)
  }

  function typedInto(element) {
    if (!(element instanceof HTMLElement) || element.readOnly || element.disabled) return false
    if (element.tagName === 'TEXTAREA' || element.isContentEditable) return true
    return element.tagName === 'INPUT' && TYPED.includes(element.type)
  }

  function show(element) {
    field = element
    wrap.className = 'typing'
    draw()
    // Keep the field in view above the keyboard, scrolling if the page can and sliding it if not.
    document.body.style.transform = ''
    element.scrollIntoView({ block: 'center' })
    const hidden = element.getBoundingClientRect().bottom + 24 - board.getBoundingClientRect().top
    if (hidden > 0) document.body.style.transform = `translateY(${-hidden}px)`
  }

  function hide() {
    field = null
    shift = false
    symbols = false
    wrap.className = ''
    document.body.style.transform = ''
  }

  // The focused element, looking inside any open shadow roots the page uses.
  function focused() {
    let element = document.activeElement
    while (element?.shadowRoot?.activeElement) element = element.shadowRoot.activeElement
    return element
  }

  function follow() {
    const element = focused()
    if (typedInto(element)) {
      if (element !== field) show(element)
    } else if (field) hide()
  }
  document.addEventListener('focusin', follow)
  // After the focus has settled: moving from one field to the next is not a reason to hide.
  document.addEventListener('focusout', () => setTimeout(follow))
  follow()

  let touched = Date.now()
  const touch = () => (touched = Date.now())
  for (const name of ['pointerdown', 'keydown', 'wheel', 'touchmove']) {
    window.addEventListener(name, touch, { capture: true, passive: true })
  }
  setInterval(() => {
    if (document.hidden) touch()
    else if (Date.now() - touched >= IDLE_AFTER_MS) {
      touch()
      leave()
    }
  }, 1000)
}

if (onPanel) {
  // hearth-ui's kiosk.ts looks for this before it offers a website.
  document.documentElement.dataset.hearthKiosk = '1'
  window.addEventListener('message', (event) => {
    if (event.source !== window || event.origin !== location.origin) return
    if (event.data?.hearth === 'open-site' && typeof event.data.url === 'string') {
      void chrome.runtime.sendMessage({ kind: 'open', url: event.data.url })
    }
  })
} else if (window === window.top) {
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start)
  else start()
}
