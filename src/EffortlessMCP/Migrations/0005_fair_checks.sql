-- minimum-application-level: 1
-- The oldest due source of each customer. A customer with many due sources can no longer keep the others waiting.
create or replace function scan.sources_due(p int) returns table (organization_id text, source_id text) language sql stable security definer set search_path = pg_catalog as $$
  select d.organization_id, d.id from (select distinct on (s.organization_id) s.organization_id, s.id, s.next_check_at from api_sources.source s where s.kind = 'url' and s.next_check_at <= now() order by s.organization_id, s.next_check_at) d order by d.next_check_at limit p $$;
