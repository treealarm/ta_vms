import { describe, expect, it } from 'vitest'
import de from './locales/de/translation.json'
import en from './locales/en/translation.json'
import es from './locales/es/translation.json'
import ru from './locales/ru/translation.json'
import zh from './locales/zh/translation.json'

const languages = ['en', 'ru', 'es', 'de', 'zh'] as const

type Json = { [key: string]: Json | string }

const documents: Record<(typeof languages)[number], Json> = {
  en: en as Json,
  ru: ru as Json,
  es: es as Json,
  de: de as Json,
  zh: zh as Json,
}

const at = (document: Json, path: string): unknown =>
  path.split('.').reduce<unknown>(
    (node, part) =>
      node && typeof node === 'object'
        ? (node as Record<string, unknown>)[part]
        : undefined,
    document,
  )

// Everything D4 puts on the screen: the Devices page, the universal form, commands, integration
// health, the command journal entry, and the manifest title keys the descriptors carry.
const requiredKeys = [
  'nav.devices',
  'devices.title',
  'devices.add',
  'devices.filter',
  'devices.filterAll',
  'devices.refresh',
  'devices.empty',
  'devices.name',
  'devices.nameRequired',
  'devices.id',
  'devices.enabled',
  'devices.newDevice',
  'devices.noFields',
  'devices.kindGone',
  'devices.conflict',
  'devices.status.disabled',
  'devices.status.alarm',
  'devices.status.offline',
  'devices.status.ok',
  'devices.status.unknown',
  'devices.field.required',
  'devices.field.integer',
  'devices.field.range',
  'devices.field.enum',
  'devices.field.pattern',
  'devices.field.unsupported',
  'devices.field.readOnly',
  'devices.instance.label',
  'devices.instance.none',
  'devices.instance.single',
  'devices.instance.required',
  'devices.instance.stale',
  'devices.instance.staleWarning',
  'devices.instance.confirmStale',
  'devices.trashAction',
  'devices.delete.title',
  'devices.delete.body',
  'devices.delete.id',
  'devices.delete.history',
  'devices.trash.title',
  'devices.trash.status.trashed',
  'devices.trash.status.deleting',
  'devices.trash.restore',
  'devices.trash.purge',
  'devices.trash.purgeConfirmTitle',
  'devices.trash.purgeConfirmBody',
  'devices.trash.events',
  'devices.trash.closedAlarms',
  'devices.commands.title',
  'devices.commands.run',
  'devices.commands.running',
  'devices.commands.accepted',
  'devices.commands.rejected',
  'devices.commands.invalid',
  'devices.commands.disabled',
  'devices.commands.noNode',
  'devices.commands.none',
  'devices.commands.repeat',
  'devices.commands.repeatChanged',
  'devices.commands.repeatExpired',
  'devices.commands.result',
  'integrations.health.title',
  'integrations.health.check',
  'integrations.health.builtin',
  'integrations.health.healthy',
  'integrations.health.degraded',
  'integrations.health.unavailable',
  'integrations.health.unknown',
  'integrations.health.probed',
  'integrations.health.failed',
  'integrations.health.activeDevices',
  'integrations.health.checkedAt',
  'integrations.health.lastError',
  'integrations.health.invalidConfigs',
  'integrations.health.timeout',
  'integrations.idempotent',
  'events.name.command',
  'events.param.command',
  'events.param.outcome',
  'events.value.accepted',
  'events.value.rejected',
  'events.value.timeout',
  'events.value.error',
  'events.kind.command',
  'deviceKind.camera',
  'deviceKind.firePanel',
  'deviceKind.testSensor',
  'deviceObject.digitalInput',
  'deviceObject.relay',
  'deviceObject.probe',
  'deviceObject.zone',
  'command.ping',
  'command.setThreshold',
  'command.setValue',
] as const

describe('D4 translations', () => {
  it.each(languages)('%s has every key D4 uses', (language) => {
    const document = documents[language]

    for (const key of requiredKeys) {
      expect(at(document, key), key).toBeTypeOf('string')
    }
  })

  it.each(languages)('%s never stores a key as its own translation', (language) => {
    const document = documents[language]

    for (const key of requiredKeys) {
      expect(at(document, key), key).not.toBe(key)
    }
  })
})
