import type { DeploymentNodeDto } from '../dto/dtos'

export type NodeConfigLagKind =
  | 'unknown'
  | 'behind'
  | 'unconfirmed'
  | 'consumersBehind'
  | 'synced'

export type NodeConfigLag =
  | { kind: 'unknown' }
  | { kind: 'behind'; applied: number; authority: number }
  | { kind: 'unconfirmed'; applied: number }
  | { kind: 'consumersBehind'; confirmed: number; applied: number }
  | { kind: 'synced'; generation: number }

type NodeConfigShape = Pick<
  DeploymentNodeDto,
  'configStatus' | 'configAuthorityGeneration' | 'configAppliedGeneration' | 'configConsumers'
>

/** Configuration lag is about the Site's desired generation versus the Node's applied and
 * confirmed generations; execution errors are reported separately and do not hide a correct
 * snapshot. */
export function nodeConfigLag(node: NodeConfigShape): NodeConfigLag {
  if (!node.configStatus) return { kind: 'unknown' }
  if (node.configAppliedGeneration < node.configAuthorityGeneration) {
    return {
      kind: 'behind',
      applied: node.configAppliedGeneration,
      authority: node.configAuthorityGeneration,
    }
  }
  const consumers = node.configConsumers ?? []
  if (consumers.length === 0) {
    return { kind: 'unconfirmed', applied: node.configAppliedGeneration }
  }
  const confirmed = Math.min(...consumers.map((consumer) => consumer.generation))
  if (confirmed < node.configAppliedGeneration) {
    return {
      kind: 'consumersBehind',
      confirmed,
      applied: node.configAppliedGeneration,
    }
  }
  return { kind: 'synced', generation: node.configAppliedGeneration }
}

export function nodeConfigExecutionErrors(
  node: Pick<DeploymentNodeDto, 'configConsumers'>,
): { consumerId: string; error: string }[] {
  return (node.configConsumers ?? [])
    .filter((consumer) => consumer.error.trim().length > 0)
    .map((consumer) => ({ consumerId: consumer.consumerId, error: consumer.error }))
}
