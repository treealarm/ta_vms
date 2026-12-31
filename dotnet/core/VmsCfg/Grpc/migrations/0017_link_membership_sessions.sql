-- Minimal link membership and session-number records shared by 47c and 47d.
--
-- Site rows hold next_session_number, the high-water mark the Site reserves from (a reserved
-- number is consumed even when the handshake dies before welcome); Node rows hold
-- accepted_session_number, the highest welcome number the Node accepted. Both are written only
-- by test provisioning until plan 47h adds the join protocol, and survive process restarts so a
-- session number is never issued again after a lost welcome.
CREATE TABLE link_membership (
  authority_id text NOT NULL,
  member_id text NOT NULL,
  membership_id text NOT NULL,
  link_id text NOT NULL,
  active boolean NOT NULL DEFAULT true,
  next_session_number bigint NOT NULL DEFAULT 1 CHECK (next_session_number > 0),
  accepted_session_number bigint NOT NULL DEFAULT 0 CHECK (accepted_session_number >= 0),
  PRIMARY KEY (authority_id, member_id, membership_id)
);

CREATE INDEX link_membership_lookup_idx
  ON link_membership (member_id, membership_id, link_id);
