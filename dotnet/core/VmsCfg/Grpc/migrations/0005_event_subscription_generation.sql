-- Plan 47e §3.2/§3.3: event subscriptions are compiled into every Node's config artifact as local
-- reactions, so saving or removing one is a declarative change for every Node even though no
-- camera row moves. Bump the generation of every enrolled Node in the same transaction; the next
-- artifact regeneration carries the new local reactions (or drops a subscription that became
-- unsupported).
CREATE FUNCTION event_subscription_node_generation_trigger() RETURNS trigger
LANGUAGE plpgsql AS $$
DECLARE
  servers text[];
BEGIN
  SELECT array_agg(DISTINCT server_id) INTO servers FROM media_server_node;
  PERFORM bump_node_config_generation(servers);
  IF TG_OP = 'DELETE' THEN
    RETURN OLD;
  END IF;
  RETURN NEW;
END;
$$;

CREATE TRIGGER event_subscription_node_generation
  AFTER INSERT OR UPDATE OR DELETE ON event_subscriptions
  FOR EACH ROW EXECUTE FUNCTION event_subscription_node_generation_trigger();

CREATE TRIGGER subscription_action_node_generation
  AFTER INSERT OR UPDATE OR DELETE ON subscription_actions
  FOR EACH ROW EXECUTE FUNCTION event_subscription_node_generation_trigger();
