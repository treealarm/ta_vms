import { useMemo, useRef } from 'react'
import { Marker, Polygon, Polyline, Tooltip } from 'react-leaflet'
import L from 'leaflet'
import type { DevicePlacementDto, LandmarkDto } from '../dto/dtos'
import type { MapLevel, MapVisual } from '../dto/mapDtos'
import { bearing, destination, distance, fovPolygon } from './geo'
import { ALARM_COLOR, FAULT_COLOR } from './cameraStatus'
import { inLayer, levelRanges } from './zoomLevels'
import { useMapZoom } from '../hooks/useMapZoom'
import { visualImageUrl } from './visualImage'

/**
 * A camera on the map: its own picture turned by the heading, when the placement carries one, and
 * the map's grey body with a nose pointing north otherwise. Either way the nose (or the lens, in a
 * picture) points the way the view cone does. The alarm ring stays round outside the rotated body
 * and never turns with it.
 */
const cameraIcon = (
  color: string, headingDeg: number, selected: boolean, alarm: CameraAlarm, visual?: MapVisual,
) => {
  const width = visual?.imageWidth || 26
  const height = visual?.imageHeight || 26
  const picture = visualImageUrl(visual?.image)
  // A live condition is red and pulses; a fault is amber. "Recent" and "returned" keep the colour
  // of their own kind at a lower opacity, so the two never read as the same event.
  const ring = alarm === 'active' ? { color: ALARM_COLOR, opacity: 1, pulse: true }
    : alarm === 'recent' ? { color: ALARM_COLOR, opacity: 0.45, pulse: false }
      : alarm === 'fault' ? { color: FAULT_COLOR, opacity: 1, pulse: true }
        : alarm === 'faultReturned' ? { color: FAULT_COLOR, opacity: 0.45, pulse: false }
          : null

  const body = picture
    ? `<img src="${picture}" alt="" draggable="false" style="width:${width}px;height:${height}px;`
      + `object-fit:contain;display:block;pointer-events:none;`
      + (selected ? 'outline:2px dashed #fff;outline-offset:2px;border-radius:4px;' : '')
      + `" />`
    : `<svg width="26" height="26" viewBox="0 0 26 26">`
      + `<path d="M13 1 L18 9 L8 9 Z" fill="${color}" stroke="#000" stroke-width="0.8"/>`
      + `<circle cx="13" cy="14" r="8" fill="${color}" stroke="${selected ? '#fff' : '#000'}" stroke-width="${selected ? 3 : 1}"/>`
      + `</svg>`

  return L.divIcon({
    className: 'vms-map-camera',
    html: `<div style="position:relative;width:${width}px;height:${height}px">`
      + (ring ? `<div class="${ring.pulse ? 'vms-alarm-pulse' : ''}" style="position:absolute;left:-4px;top:-4px;`
        + `width:${width + 8}px;height:${height + 8}px;`
        + `border-radius:50%;border:3px solid ${ring.color};opacity:${ring.opacity};box-sizing:border-box"></div>` : '')
      + `<div style="width:${width}px;height:${height}px;transform:rotate(${headingDeg}deg);transform-origin:center">`
      + body
      + `</div></div>`,
    iconSize: [width, height],
    iconAnchor: [width / 2, height / 2],
  })
}

/**
 * The link into the device's diagram that stands beside a selected camera: a thumbnail of what the
 * diagram opens on, ringed with a dashed line so it reads as a way in rather than as a node somebody
 * placed on the plan.
 */
const diagramLinkIcon = (visual?: MapVisual) => {
  const width = visual?.imageWidth || 34
  const height = visual?.imageHeight || 34
  const picture = visualImageUrl(visual?.image)
  const body = picture
    ? `<img src="${picture}" alt="" draggable="false" style="width:${width}px;height:${height}px;object-fit:contain;display:block;pointer-events:none" />`
    : `<svg width="34" height="24" viewBox="0 0 34 24">`
      + `<rect x="2" y="2" width="30" height="20" rx="3" fill="none" stroke="#4fc3f7" stroke-width="1.5"/>`
      + `<path d="M7 8h20M7 12h20M7 16h12" stroke="#4fc3f7" stroke-width="1.2"/>`
      + `</svg>`

  return L.divIcon({
    className: 'vms-map-diagram-link',
    html: `<div style="width:${width + 8}px;height:${height + 8}px;box-sizing:border-box;`
      + `border:2px dashed #4fc3f7;border-radius:8px;padding:2px;`
      + `background:rgba(28,38,48,0.75);display:flex;align-items:center;justify-content:center;`
      + `box-shadow:0 1px 4px rgba(0,0,0,0.45)">${body}</div>`,
    iconSize: [width + 8, height + 8],
    iconAnchor: [(width + 8) / 2, (height + 8) / 2],
  })
}

/** The diagram a selected camera offers a way into, beside it on the canvas. */
export type CameraDiagramLink = { label: string; visual?: MapVisual; onOpen: () => void }

/**
 * What a camera's ring says: a live condition alarm, one closed lately, a live fault, or a fault
 * whose part reports again and waits for the operator's reset. A reset fault has no ring.
 */
export type CameraAlarm = 'active' | 'recent' | 'fault' | 'faultReturned' | null

const headingHandleIcon = L.divIcon({
  className: 'vms-map-handle',
  html: '<div style="width:14px;height:14px;border-radius:50%;background:#fff;border:2px solid #1976d2;cursor:grab"></div>',
  iconSize: [14, 14],
  iconAnchor: [7, 7],
})

const landmarkIcon = (selected: boolean) => L.divIcon({
  className: 'vms-map-landmark',
  html: `<div style="width:14px;height:14px;transform:rotate(45deg);background:#ffca28;`
    + `border:${selected ? '3px solid #fff' : '1px solid #000'}"></div>`,
  iconSize: [14, 14],
  iconAnchor: [7, 7],
})

type CameraProps = {
  placement: DevicePlacementDto
  label: string
  color: string
  /** The placement's own picture, when the administrator gave it one: drawn instead of the dot. */
  visual?: MapVisual
  /** Where to enter the device's diagram, offered beside the camera while it is selected. */
  diagramLink?: CameraDiagramLink
  selected?: boolean
  /** Lets the marker be dragged, and, when selected, its cone be turned and stretched. */
  editable?: boolean
  /** Whether the marker takes clicks at all; a tool that draws or places works through it. */
  interactive?: boolean
  dimmed?: boolean
  alarm?: CameraAlarm
  /** The scale layers; with `zoomLevel`, the marker and its cone are hidden outside the range. */
  levels?: MapLevel[]
  zoomLevel?: string
  onSelect?: () => void
  /** commit is false while dragging and true when the handle is let go. */
  onChange?: (placement: DevicePlacementDto, commit: boolean) => void
}

/** A camera and its view cone. heading 0 points the cone north, clockwise from there. */
export function CameraMarker({
  placement, label, color, visual, diagramLink, selected, editable, interactive = true, dimmed,
  alarm = null, levels, zoomLevel, onSelect, onChange,
}: CameraProps) {
  const zoom = useMapZoom()
  const ranges = useMemo(() => levelRanges(levels ?? []), [levels])

  const p = placement
  const heading = p.headingDeg ?? 0
  const range = p.rangeM ?? 0
  const cone = fovPolygon(p)
  const tip = destination({ lat: p.lat, lon: p.lon }, heading, range)
  // North-east of the camera, the same few metres the service puts a diagram drawn by hand at.
  const linkAt = destination({ lat: p.lat, lon: p.lon }, 45, 5)
  const startRef = useRef(p)
  // One icon object per look: a marker handed a new one rebuilds its element, which ends a drag.
  const icon = useMemo(
    () => cameraIcon(color, heading, !!selected, alarm, visual),
    [color, heading, selected, alarm, visual],
  )

  // A camera is drawn on its own scale layer like any other node; without one it is always drawn.
  if (levels && !inLayer(ranges, zoomLevel, zoom)) return null

  const moveCamera = (e: L.LeafletEvent, commit: boolean) => {
    const at = (e.target as L.Marker).getLatLng()
    onChange?.({ ...startRef.current, lat: at.lat, lon: at.lng }, commit)
  }

  const aimCone = (e: L.LeafletEvent, commit: boolean) => {
    const at = (e.target as L.Marker).getLatLng()
    const apex = { lat: p.lat, lon: p.lon }
    const to = { lat: at.lat, lon: at.lng }
    onChange?.({
      ...p,
      headingDeg: Math.round(bearing(apex, to)),
      rangeM: Math.max(1, Math.round(distance(apex, to))),
    }, commit)
  }

  return (
    <>
      {/* The cone is a picture of the view, not a target: a click goes through it to whatever
          stands in the coverage — a node's point, another camera. The camera itself is picked by
          its marker. A placement without geometry has nothing to draw. */}
      {cone.length > 0 && (
        <Polygon
          positions={cone}
          interactive={false}
          pathOptions={{ color, weight: 1, fillColor: color, fillOpacity: dimmed ? 0.05 : selected ? 0.25 : 0.12, opacity: dimmed ? 0.3 : 0.8 }}
        />
      )}      <Marker
        // A new key remounts the marker when a tool starts taking the click: Leaflet makes an
        // element a mouse target once, when it is created, and a later option change does not.
        key={interactive ? 'interactive' : 'passive'}
        position={[p.lat, p.lon]}
        icon={icon}
        opacity={dimmed ? 0.45 : 1}
        interactive={interactive}
        draggable={!!editable && interactive}
        eventHandlers={interactive ? {
          click: () => onSelect?.(),
          dragstart: () => { startRef.current = p },
          drag: (e) => moveCamera(e, false),
          dragend: (e) => moveCamera(e, true),
        } : undefined}
      >
        <Tooltip direction="top" offset={[0, -12]}>{label}</Tooltip>
      </Marker>
      {interactive && editable && selected && (
        <>
          <Polyline positions={[[p.lat, p.lon], [tip.lat, tip.lon]]} pathOptions={{ color: '#fff', weight: 1, dashArray: '4 4' }} interactive={false} />
          <Marker
            position={[tip.lat, tip.lon]}
            icon={headingHandleIcon}
            draggable
            eventHandlers={{ drag: (e) => aimCone(e, false), dragend: (e) => aimCone(e, true) }}
          />
        </>
      )}
      {/* The way into the device's diagram: only while the camera is picked, and only when the
          device has one. It is a link, not a node — the plan itself carries no second card. */}
      {interactive && selected && diagramLink && (
        <Marker
          position={[linkAt.lat, linkAt.lon]}
          icon={diagramLinkIcon(diagramLink.visual)}
          zIndexOffset={800}
          eventHandlers={{
            click: (e) => { L.DomEvent.stopPropagation(e); diagramLink.onOpen() },
          }}
        >
          <Tooltip direction="top" offset={[0, -20]}>{diagramLink.label}</Tooltip>
        </Marker>
      )}
    </>
  )
}

type LandmarkProps = {
  landmark: LandmarkDto
  selected?: boolean
  editable?: boolean
  /** Whether the marker takes clicks at all; the drawing tools work through it. */
  interactive?: boolean
  /** The scale layers; with `zoomLevel`, the marker is hidden outside the range. */
  levels?: MapLevel[]
  zoomLevel?: string
  onSelect?: () => void
  onMove?: (lat: number, lon: number) => void
}

export function LandmarkMarker({
  landmark, selected, editable, interactive = true, levels, zoomLevel, onSelect, onMove,
}: LandmarkProps) {
  const icon = useMemo(() => landmarkIcon(!!selected), [selected])
  const zoom = useMapZoom()
  const ranges = useMemo(() => levelRanges(levels ?? []), [levels])
  // A landmark is drawn on its own scale layer like any other node.
  if (levels && !inLayer(ranges, zoomLevel, zoom)) return null

  return (
    <Marker
      // Remounted when it stops taking clicks, for the same reason as the camera's marker.
      key={interactive ? 'interactive' : 'passive'}
      position={[landmark.lat, landmark.lon]}
      icon={icon}
      // Above a camera or a shape it may stand on, so that clicking it picks the landmark rather
      // than what lies beneath.
      zIndexOffset={1000}
      interactive={interactive}
      draggable={!!editable && interactive}
      eventHandlers={interactive ? {
        click: (e) => {
          // Selecting an existing landmark never places a second one on top of it.
          L.DomEvent.stopPropagation(e)
          onSelect?.()
        },
        dragend: (e) => {
          const at = (e.target as L.Marker).getLatLng()
          onMove?.(at.lat, at.lng)
        },
      } : undefined}
    >
      <Tooltip direction="top" offset={[0, -8]}>
        {landmark.name}{landmark.heightM ? ` · ${landmark.heightM} m` : ''}
      </Tooltip>
    </Marker>
  )
}
