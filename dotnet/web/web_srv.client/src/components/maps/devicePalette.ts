import type { DeviceDto, DevicePlacementDto, SpaceDto } from '../../dto/dtos'

/** One device in the placement palette, with where it stands relative to the open space. */
export type PaletteItem = {
  device: DeviceDto
  /** Its picture on this space. */
  here?: DevicePlacementDto
  /** Where it really stands, when that is another space. */
  elsewhere?: SpaceDto
}

export type PaletteSection = {
  /** The container's id, or '' for devices without one. */
  key: string
  title: string
  items: PaletteItem[]
}

/**
 * The loaded page of the registry, grouped the way an administrator looks for a device: by the
 * server it is deployed on ("without server" last), and within a group with what is drawn here
 * first, what is still to be placed next, and what stands in another space last. The grouping is
 * over what is loaded — a search, kind or server filter narrows the request, not this function.
 */
export function paletteSections(
  devices: readonly DeviceDto[],
  placements: readonly DevicePlacementDto[],
  spaces: readonly SpaceDto[],
  serverIds: readonly string[],
  spaceId: string,
): PaletteSection[] {
  const groups = new Map<string, PaletteItem[]>()
  for (const device of devices) {
    const here = placements.find(
      (placement) => placement.deviceId === device.id && placement.spaceId === spaceId)
    const reference = placements.find(
      (placement) => placement.deviceId === device.id && placement.isReference)
    const elsewhere = reference && reference.spaceId !== spaceId
      ? spaces.find((space) => space.id === reference.spaceId)
      : undefined

    const key = device.containerId || ''
    const items = groups.get(key) ?? []
    items.push({ device, here, elsewhere })
    groups.set(key, items)
  }

  const rank = (item: PaletteItem) => (item.here ? 0 : item.elsewhere ? 2 : 1)
  const byName = (a: PaletteItem, b: PaletteItem) =>
    (a.device.name || a.device.id).localeCompare(b.device.name || b.device.id)

  // The deployment's servers in their own order, then a container the list does not know, then
  // the devices that have none.
  const ordered = [
    ...serverIds.filter((id) => groups.has(id)),
    ...[...groups.keys()].filter((key) => key && !serverIds.includes(key)),
    ...(groups.has('') ? [''] : []),
  ]
  return ordered.map((key) => ({
    key: key || 'none',
    title: key,
    items: (groups.get(key) ?? []).sort((a, b) => rank(a) - rank(b) || byName(a, b)),
  }))
}
