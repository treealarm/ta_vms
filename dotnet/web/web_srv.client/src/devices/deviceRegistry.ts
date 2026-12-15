/**
 * Which detail component a device gets. Most kinds use the universal form built from the
 * descriptor; only the camera has a specialized one. The table is explicit for pairs that look
 * typed but are not, so adding a specialized kind is a deliberate edit and not an accident of its
 * name.
 */
export type DeviceDetailKind = 'camera' | 'generic'

const DETAIL_KIND: Record<string, DeviceDetailKind> = {
  'camera:onvif': 'camera',
  // A panel is a typed-looking kind with no specialized admin component: the universal form is
  // the right one, and this line says so.
  'fire_panel:bacnet': 'generic',
}

export function detailKind(kind: string, integration: string): DeviceDetailKind {
  return DETAIL_KIND[`${kind}:${integration}`] ?? (kind === 'camera' ? 'camera' : 'generic')
}
