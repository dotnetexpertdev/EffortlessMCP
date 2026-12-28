-- minimum-application-level: 1
-- A withdrawn destination stays, so that history stays readable, but no tool may use it until it is set again.
alter table tool_registry.destination add column withdrawn_at timestamptz;

-- The same bytes are read again when the import rules change. That gives a new snapshot; the old one is never altered.
alter table api_sources.snapshot add column rules_version int not null default 1;
alter table api_sources.snapshot drop constraint snapshot_organization_id_source_id_raw_hash_key;
alter table api_sources.snapshot add constraint snapshot_bytes_and_rules unique (organization_id, source_id, raw_hash, rules_version);

-- Snapshots still cannot be changed or deleted by the application. One function may delete a snapshot that nothing uses.
create or replace function platform.immutable() returns trigger language plpgsql set search_path = pg_catalog as $$ begin
  if tg_op = 'DELETE' and tg_table_schema = 'api_sources' and current_user <> 'effortlessmcp_app' and current_setting('effortlessmcp.removing', true) = 'snapshot' then return old; end if;
  raise exception 'This record cannot be changed.' using errcode = '42501';
end $$;
create function api_sources.remove_snapshot(p_organization text, p_snapshot text) returns text language plpgsql security definer set search_path = pg_catalog as $$
declare used text; begin
  if p_organization is distinct from current_setting('effortlessmcp.organization', true) then raise exception 'wrong organisation' using errcode = '42501'; end if;
  perform 1 from api_sources.snapshot where organization_id = p_organization and id = p_snapshot for update; if not found then return 'missing'; end if;
  select 'release ' || r.number into used from tool_registry.release r where r.organization_id = p_organization and position('"' || p_snapshot || '"' in r.content) > 0 order by r.number desc limit 1; if used is not null then return used; end if;
  select 'the tool ' || t.name into used from tool_registry.tool t where t.organization_id = p_organization and (t.snapshot_id = p_snapshot or t.pending_snapshot_id = p_snapshot) limit 1; if used is not null then return used; end if;
  if exists (select 1 from api_sources.source s where s.organization_id = p_organization and s.validated_snapshot = p_snapshot) then return 'the source, as its current version'; end if;
  perform set_config('effortlessmcp.removing', 'snapshot', true);
  delete from api_sources.snapshot_check where organization_id = p_organization and snapshot_id = p_snapshot; delete from api_sources.operation where organization_id = p_organization and snapshot_id = p_snapshot; delete from api_sources.snapshot where organization_id = p_organization and id = p_snapshot;
  perform set_config('effortlessmcp.removing', '', true); return '';
end $$;
revoke all on function api_sources.remove_snapshot(text, text) from public;
grant execute on function api_sources.remove_snapshot(text, text) to effortlessmcp_app;

-- Sign-in services that were removed from the settings. An older release does not bring them back.
alter table organizations.environment add column refused_issuers text[] not null default '{}';
