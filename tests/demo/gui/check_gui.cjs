/* Acceptance through the browser: what check_demo.py cannot see.

   check_demo.py walks the demo over REST, so it proves the API answers; this proves the operator's
   own clicks reach that API. That is a thin layer, and the bugs live in it — M2.11's part placement
   worked in the code and not in the GUI, because the palette's pick never armed the click and the
   landmarks kept catching it. No API check could have noticed.

   It is an acceptance tool, not a regression suite: it needs the whole dev stack and the simulator
   running, it is slow, and it changes the demo (and puts it back). Run it by hand at a milestone,
   beside check_demo.py.

     cd tests/demo/gui && npm install && npx playwright install chromium
     node check_gui.cjs                     # VMS_WEB defaults to http://localhost:5173

   Environment: VMS_WEB, VMS_USER, VMS_PASS, SHOTS (screenshots; ./shots by default). */
const { chromium } = require('playwright')
const path = require('path')

const BASE = process.env.VMS_WEB || 'http://localhost:5173'
// The ordinary smoke runs without a fire panel; the D6 acceptance run requires one.
const REQUIRE_FIRE_PANEL = process.env.REQUIRE_FIRE_PANEL === '1'
const USER = process.env.VMS_USER || 'admin'
const PASS = process.env.VMS_PASS || 'admin'
const SHOTS = process.env.SHOTS || path.join(__dirname, 'shots')

const results = []
function check(ok, what, detail = '') {
  results.push({ ok, what, detail })
  console.log(`${ok ? '  ok  ' : ' FAIL '} ${what}${detail ? ` — ${detail}` : ''}`)
  return ok
}

async function shot(page, name) {
  await page.screenshot({ path: path.join(SHOTS, name) }).catch(() => {})
}

async function login(page) {
  await page.goto(`${BASE}/login`, { waitUntil: 'domcontentloaded' })
  const inputs = page.locator('input')
  await inputs.nth(0).fill(USER)
  await inputs.nth(1).fill(PASS)
  await page.getByRole('button', { name: /sign in/i }).click()
  await page.waitForURL(/\/admin|\/operator/, { timeout: 20000 })
}

/**
 * The demo's nodes, read through the same session the browser holds: a space's id is the server's
 * and a picture's is made on every install, so nothing here may be baked into the script.
 */
async function demoNodes(page) {
  return page.evaluate(async () => {
    const get = async (url) => {
      const response = await fetch(url)
      if (!response.ok) throw new Error(`${url} answered ${response.status}`)
      return response.json()
    }
    const spaces = await get('/api/spatial/spaces')
    const map1 = spaces.find((space) => space.name === 'map1')
    const plan1 = spaces.find((space) => space.name === 'plan1')
    if (!map1 || !plan1) throw new Error('the demo world is not installed: map1/plan1 are missing')
    const kids = async (id) =>
      (await get(`/api/map/objects/parent?parentId=${id}&count=1000`)).children ?? []
    const cameras = await get('/api/live/cameras')
    const cam1 = cameras.find((camera) => camera.name === 'cam1')
    if (!cam1) throw new Error('camera cam1 is not provisioned')

    const pictures = (await kids(map1.id))
      .filter((node) => node.nodeKind === 'part' && /^relay4 rep\d+$/.test(node.name ?? ''))
      .sort((a, b) => Number(a.name.split('rep')[1]) - Number(b.name.split('rep')[1]))
    const cameraPicture = (await kids(plan1.id)).find((node) => node.cameraId === cam1.cameraId)

    return { relay: pictures[0], cameraPicture, camera: cam1, plan: plan1, map: map1 }
  })
}

/** The relay's controls are operation buttons, not a switch: one turns it on, one off. */
const relayButton = (page, on) =>
  page.getByRole('button', { name: on ? /^turn on$/i : /^turn off$/i }).first()

/** A guard is set with the Arm/Disarm operations of the same control block. */
const guardButton = (page, on) =>
  page.getByRole('button', { name: on ? /^arm$/i : /^disarm$/i }).first()

async function clickWhenReady(page, button, timeout = 20000) {
  const deadline = Date.now() + timeout
  while (Date.now() < deadline) {
    // The inspector asks the server what the object is before it can offer its operations; a
    // missing button is "not yet", never "off".
    if ((await button.count()) > 0) {
      await button.click()
      await page.waitForTimeout(1500)
      return true
    }
    await page.waitForTimeout(500)
  }
  return false
}

async function setRelay(page, on, timeout = 20000) {
  if (!(await clickWhenReady(page, relayButton(page, on), timeout))) return false
  const state = page.getByText(on ? 'Active' : 'Inactive', { exact: true }).first()
  return state.waitFor({ timeout: 10000 }).then(() => true).catch(() => false)
}

async function setGuard(page, on, timeout = 20000) {
  return clickWhenReady(page, guardButton(page, on), timeout)
}

/** Open a node on the operator's map by its deep link — the way the journal opens one. */
async function openOnMap(page, nodeId) {
  await page.goto(`${BASE}/operator/map?node=${nodeId}`, { waitUntil: 'domcontentloaded' })
}

/** A leaf of the operator's navigation: the workplace's tabs are leaves there, not MUI tabs. */
const navLeaf = (page, name) =>
  page.getByRole('navigation', { name: 'Operator navigation' })
    .getByRole('button', { name, exact: true })

/** A row of the object tree, which the same navigation panel holds under its leaves. */
const treeRow = (page, name) =>
  page.getByRole('navigation', { name: 'Operator navigation' })
    .getByRole('button', { name })

/** The alarms whose condition holds right now, read through the session's own API: the map's list
    is what the operator sees, but it refreshes on a poll and counts rows, which a full list drops. */
const activeAlarms = (page) => page.evaluate(async () => {
  const response = await fetch('/api/map/alarms', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ pageSize: 100 }),
  })
  if (!response.ok) throw new Error(`/api/map/alarms answered ${response.status}`)
  const data = await response.json()
  return (data.open?.alarms ?? []).filter((alarm) => alarm.status === 'active').length
})

/** The relay4 pictures standing on map1, by id — a diff around the placement click is what it made. */
const relayPictureIds = (page) => page.evaluate(async () => {
  const spaces = await (await fetch('/api/spatial/spaces')).json()
  const map1 = spaces.find((space) => space.name === 'map1')
  const page_ = await (await fetch(`/api/map/objects/parent?parentId=${map1.id}&count=1000`)).json()
  return (page_.children ?? [])
    .filter((node) => node.nodeKind === 'part' && /^relay4 rep\d+$/.test(node.name ?? ''))
    .map((node) => node.id)
})

/** The first fire panel in the registry, or null when the stack has none. */
const firePanel = (page) => page.evaluate(async () => {
  const response = await fetch('/api/devices?kind=fire_panel')
  if (!response.ok) throw new Error(`/api/devices?kind=fire_panel answered ${response.status}`)
  const data = await response.json()
  return (data.devices ?? [])[0] ?? null
})

/** The panel's placement on map1, if this run (or an earlier one) left it there. */
const panelPlacement = (page, deviceId, spaceId) => page.evaluate(async ([id, space]) => {
  const response = await fetch('/api/spatial/placements')
  if (!response.ok) throw new Error(`/api/spatial/placements answered ${response.status}`)
  const rows = await response.json()
  return (rows ?? []).find((row) => row.deviceId === id && row.spaceId === space) ?? null
}, [deviceId, spaceId])

const removePanelPlacement = (page, deviceId, spaceId) => page.evaluate(async ([id, space]) => {
  await fetch(`/api/spatial/placements/${id}/${space}`, { method: 'DELETE' })
}, [deviceId, spaceId])

const escapeRegex = (value) => value.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')

/** Taking away what this check placed is housekeeping, not acceptance: the session's own API. */
const deleteNodes = (page, ids) => page.evaluate(async (ids) => {
  await fetch('/api/map/admin/objects', {
    method: 'DELETE',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ ids }),
  })
}, ids)

;(async () => {
  const browser = await chromium.launch({ channel: 'chrome', headless: true })
  const page = await browser.newPage({ viewport: { width: 1600, height: 1000 } })
  page.setDefaultTimeout(30000)

  try {
    await login(page)
    check(true, 'the browser signs in')
    const nodes = await demoNodes(page)

    // ── 1. The relay on the map, switched from its inspector ──────────────────
    try {
      if (!check(nodes.relay, 'the world places relay4 on the map')) throw new Error('no picture')
      await openOnMap(page, nodes.relay.id)
      await page.getByText(nodes.relay.name, { exact: true }).first().waitFor({ timeout: 30000 })
      // The deep link opens the object's Overview, not an alarm list: the workplace's whole point.
      const overviewLeaf = navLeaf(page, 'Overview')
      check(await overviewLeaf.count() > 0, 'a node deep link opens the object on its Overview tab')
      const relayControls = await page.getByRole('button', { name: /^turn (on|off)$/i }).count()
      check(relayControls === 2,
        'the object overview offers the relay on and off controls', `${relayControls} buttons`)
      check(await setRelay(page, false), 'the relay starts off')
      await shot(page, '01-map-relay.png')

      check(await setRelay(page, true), 'the control on the map turns the relay on')
      await shot(page, '02-map-relay-active.png')
    } catch (e) {
      check(false, 'the relay on the map', e.message)
    }

    // ── 2. The button raises the alarm the map lists ──────────────────────────
    // An alarm is the condition, not the arming: it stays open while the contact is closed and
    // closes only when the contact opens. So the camera is armed with the relay off, and the
    // alarm is the relay's own doing — which is also the operator's story.
    try {
      // A camera is guarded from its own Control tab: the tree selects the object, the tab shows
      // its handles. The old Control page is a redirect into that tab.
      await page.goto(`${BASE}/operator/control`, { waitUntil: 'domcontentloaded' })
      await page.waitForURL(/\/operator\/map\?.*tab=control/, { timeout: 15000 })
      check(true, 'the Control route redirects to the workplace Control tab')

      await openOnMap(page, nodes.cameraPicture.id)
      await page.getByText(nodes.cameraPicture.name, { exact: true }).first()
        .waitFor({ timeout: 30000 })
      await navLeaf(page, 'Control').click()
      await page.waitForTimeout(2000)
      check(await setGuard(page, true), 'the camera is armed from its Control tab')
      await shot(page, '03-camera-armed.png')

      await openOnMap(page, nodes.relay.id)
      await page.getByText(nodes.relay.name, { exact: true }).first().waitFor({ timeout: 30000 })
      check(await setRelay(page, false), 'the relay is off: the sensor is open')
      await page.waitForTimeout(3000)
      const before = await activeAlarms(page)
      check(before === 0, 'nothing is alarming while the contact is open', `${before} active`)

      // The switch is on the object's own tab; the queue has its own tab beside it.
      check(await setRelay(page, true), 'the relay is switched on from the overview')

      const deadline = Date.now() + 60000
      let after = before
      while (Date.now() < deadline) {
        after = await activeAlarms(page)
        if (after > before) break
        await page.waitForTimeout(2000)
      }
      check(after > before, 'the closed contact raises an alarm', `${before} → ${after} active`)

      // And the operator sees it: the Alarms tab names the sensor's live condition.
      await navLeaf(page, 'Alarms').click()
      const listed = await page.getByText(/Sensor · Active/).first()
        .waitFor({ timeout: 30000 }).then(() => true).catch(() => false)
      check(listed, 'the Alarms tab lists the alarm as Sensor · Active')
      await shot(page, '04-sensor-alarm.png')

      // The contact is opened again here, so the checks after this one run on a quiet demo.
      await navLeaf(page, 'Overview').click()
      check(await setRelay(page, false), 'the relay is switched off, the alarm with it')
    } catch (e) {
      check(false, 'the alarm through the browser', e.message)
    }

    // ── 3. Placing a part from the palette ────────────────────────────────────
    try {
      await page.goto(`${BASE}/admin/maps`, { waitUntil: 'domcontentloaded' })
      await page.getByRole('button', { name: 'map1' }).first().click()
      await page.locator('.leaflet-container').waitFor({ timeout: 30000 })

      // Devices is the default tab; open the camera and pick its fourth relay.
      const camRow = page.locator('[role="button"]').filter({ hasText: /^cam1/ }).first()
      await camRow.waitFor({ timeout: 30000 })
      await camRow.getByRole('button').first().click() // the chevron: read the parts
      const partRow = page.locator('[role="button"]').filter({ hasText: 'relay4' }).first()
      await partRow.waitFor({ timeout: 30000 })
      await partRow.click()

      const picking = await page.getByText(/Click the map to place relay4/i)
        .waitFor({ timeout: 10000 }).then(() => true).catch(() => false)
      check(picking, 'picking a part from the palette puts the editor into placement')
      await shot(page, '05-palette-picking.png')
      if (!picking) throw new Error('the click was not armed')

      // A click on empty map, clear of the world's own pictures.
      const before = await relayPictureIds(page)
      const box = await page.locator('.leaflet-container').boundingBox()
      await page.mouse.click(box.x + box.width * 0.3, box.y + box.height * 0.78)
      await page.waitForTimeout(2500)
      const placed = await page.getByText(/^relay4 rep\d+$/, { exact: false }).last()
        .waitFor({ timeout: 15000 }).then(() => true).catch(() => false)
      check(placed, 'the click places a replica, named by the server')
      await shot(page, '06-part-placed.png')

      // The demo's own picture stays; what this check placed goes, so a second run starts clean.
      const added = (await relayPictureIds(page)).filter((id) => !before.includes(id))
      check(added.length === 1, 'exactly one replica appeared', `${added.length} new`)
      if (added.length) await deleteNodes(page, added)
    } catch (e) {
      check(false, 'placing a part from the palette', e.message)
    }

    // ── 4. A fire panel from the palette (the strict D6 acceptance) ───────────
    try {
      const panel = await firePanel(page)
      if (!panel) {
        check(!REQUIRE_FIRE_PANEL,
          REQUIRE_FIRE_PANEL
            ? 'the fire panel is provisioned for the strict D6 run'
            : 'skipped: no panel provisioned (ordinary smoke)')
      } else {
        // A placement left by an earlier run would make the row select the picture instead of
        // arming the placement; remove it and read the placements again.
        if (await panelPlacement(page, panel.id, nodes.map.id))
          await removePanelPlacement(page, panel.id, nodes.map.id)

        await page.goto(`${BASE}/admin/maps`, { waitUntil: 'domcontentloaded' })
        await page.getByRole('button', { name: 'map1' }).first().click()
        await page.locator('.leaflet-container').waitFor({ timeout: 30000 })
        await page.getByPlaceholder('Search devices by name').fill(panel.name)

        const row = page.locator('[role="button"]').filter({ hasText: panel.name }).first()
        await row.waitFor({ timeout: 30000 })
        await row.click()

        const hint = await page.getByText(`Click the map to place ${panel.name}`, { exact: true })
          .waitFor({ timeout: 10000 }).then(() => true).catch(() => false)
        check(hint, 'picking the panel from the palette arms the placement')
        await shot(page, '05b-panel-picking.png')
        if (!hint) throw new Error('the panel click was not armed')

        const box = await page.locator('.leaflet-container').boundingBox()
        await page.mouse.click(box.x + box.width * 0.7, box.y + box.height * 0.2)
        await page.waitForTimeout(2500)

        const placed = await page.getByText(new RegExp(`^${escapeRegex(panel.name)} rep\\d+$`))
          .last().waitFor({ timeout: 15000 }).then(() => true).catch(() => false)
        check(placed, 'the click places the panel')
        await shot(page, '05c-panel-placed.png')

        check(await panelPlacement(page, panel.id, nodes.map.id) !== null,
          'the map has a placement row for the panel')

        await removePanelPlacement(page, panel.id, nodes.map.id)
        await page.waitForTimeout(1000)
        check(await panelPlacement(page, panel.id, nodes.map.id) === null,
          'the panel placement is removed again')
      }
    } catch (e) {
      check(false, 'placing the fire panel from the palette', e.message)
    }

    // ── 5. The camera's rear panel ────────────────────────────────────────────
    try {
      await openOnMap(page, nodes.cameraPicture.id)
      await page.getByRole('button', { name: /Device diagram/i }).click()
      await page.waitForTimeout(3000)
      // The socket names are painted into the panel's picture, an <img>; what the page puts in the
      // DOM is one element per bound part, each titled with its name and its states.
      for (const part of ['sensor1', 'relay1', 'relay2', 'relay3', 'relay4']) {
        const element = page.locator(`[title^="${part}"]`).first()
        const there = await element.waitFor({ timeout: 8000 }).then(() => true).catch(() => false)
        check(there, `the rear panel binds ${part} to its socket`)
      }
      await shot(page, '07-camera-panel.png')
    } catch (e) {
      check(false, 'the camera panel', e.message)
    }

    // ── 6. Put the demo back: the relay off, the camera off guard ─────────────
    try {
      await openOnMap(page, nodes.relay.id)
      await page.getByText(nodes.relay.name, { exact: true }).first().waitFor({ timeout: 30000 })
      check(await setRelay(page, false), 'the relay is switched off again')

      await openOnMap(page, nodes.cameraPicture.id)
      await page.getByText(nodes.cameraPicture.name, { exact: true }).first()
        .waitFor({ timeout: 30000 })
      await navLeaf(page, 'Control').click()
      await page.waitForTimeout(2000)
      check(await setGuard(page, false), 'the camera is left off guard')
    } catch (e) {
      check(false, 'putting the demo back', e.message)
    }

    // ── 7. The workplace's context: a deep link, its restore, the scope and the tree ──
    try {
      await page.goto(`${BASE}/operator/map?node=${nodes.plan.id}&tab=alarms&scope=all`,
        { waitUntil: 'domcontentloaded' })
      await page.waitForTimeout(3000)
      // One queue, and its header says which area it holds: the deep link named the whole system.
      const wholeSystem = page.getByText('Alarms · Whole system', { exact: true })
      check(await wholeSystem.count() > 0,
        'a deep link opens the tab in the scope it names')
      check(await page.getByText('plan1', { exact: true }).count() > 0,
        'the deep-linked node is revealed in the tree')

      await page.reload({ waitUntil: 'domcontentloaded' })
      await page.waitForTimeout(3000)
      check(page.url().includes('tab=alarms') && page.url().includes('scope=all'),
        'a reload restores the node, the tab and the scope', page.url())
      check(await wholeSystem.count() > 0,
        'the restored page keeps the whole-system scope')

      // Picking an object narrows the queue to its area: the override is dropped.
      await treeRow(page, 'map1').first().click()
      await page.waitForTimeout(1000)
      check(!page.url().includes('scope=all'),
        'selecting an object drops the scope parameter', page.url())

      // The tree toggles the selection: the row that is already selected clears it.
      await treeRow(page, 'map1').first().click()
      await page.waitForTimeout(1000)
      check(!page.url().includes('node='),
        'a second click on the selected row clears the selection', page.url())
      check(await page.locator('aside[aria-label="Selected object"]').count() === 0,
        'clearing the selection closes the details panel')

      // The folded tree stays mounted — its search text, scroll and selection survive the fold —
      // so the check is visibility, not presence. An object is selected again first, to have a
      // selection to keep.
      await treeRow(page, 'plan1').first().click()
      await page.waitForTimeout(1000)
      const treeSearch = page.getByPlaceholder('Search objects')
      await page.getByRole('button', { name: 'Hide the object tree' }).click()
      await page.waitForTimeout(500)
      check(!(await treeSearch.isVisible()),
        'the collapsed tree hides its search')
      await page.getByRole('button', { name: 'Show the object tree' }).click()
      await page.waitForTimeout(500)
      check(await treeSearch.isVisible(),
        'the tree expands again with the object still selected')
      const selectedRow = await treeRow(page, 'plan1').first().getAttribute('class') ?? ''
      check(selectedRow.includes('Mui-selected'),
        'the fold kept the object selected')

    } catch (e) {
      check(false, 'the workplace context', e.message)
    }
  } finally {
    await browser.close()
  }

  const failed = results.filter((result) => !result.ok)
  console.log(`\n${results.length - failed.length}/${results.length} passed`)
  if (failed.length) {
    console.log('Screenshots: ' + SHOTS)
  }
  process.exit(failed.length === 0 ? 0 : 1)
})().catch((e) => {
  console.error(e)
  process.exit(1)
})
