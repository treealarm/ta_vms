-- Plan 47b: the Site's durable identity and the active-node selection.
--
-- site_id is generated once by the database and never derived from the map tree, CORE_ADDRESS or
-- TAVMS_DISTRIBUTED_DIR. Existing deployments receive one value here; a new deployment row inherits
-- the column default, and nothing rewrites it afterwards.
ALTER TABLE deployment
  ADD COLUMN site_id uuid NOT NULL DEFAULT gen_random_uuid();

-- One-time import of legacy MEDIA_SERVER_PAIRS into a new Site registry. Legacy profiles keep
-- seeding from env at every start and never set this marker.
ALTER TABLE deployment
  ADD COLUMN pairs_imported boolean NOT NULL DEFAULT false;

-- A row is an active node for routing and assignment checks while active. Rows imported from an
-- old configuration, registered without admission, or retired as historical sources keep their
-- data but are excluded from the active selection (transitions arrive in plan 47h).
ALTER TABLE media_server_node
  ADD COLUMN active boolean NOT NULL DEFAULT true;

-- New rows start with enrollment closed; the legacy core opens it explicitly during setup.
ALTER TABLE deployment
  ALTER COLUMN enrollment_open SET DEFAULT false;
