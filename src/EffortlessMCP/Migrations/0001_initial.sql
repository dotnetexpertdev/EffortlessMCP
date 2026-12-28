-- minimum-application-level: 1
-- Roles: the migration role owns everything. effortlessmcp_app serves requests and owns nothing. effortlessmcp_scan owns the few functions that look across tenants; nobody can sign in as it.
do $$ begin
  if not exists (select from pg_roles where rolname = 'effortlessmcp_app') then create role effortlessmcp_app login nosuperuser nocreatedb nocreaterole nobypassrls; end if;
  if not exists (select from pg_roles where rolname = 'effortlessmcp_scan') then create role effortlessmcp_scan nologin nosuperuser nocreatedb nocreaterole bypassrls; end if;
end $$;
create schema organizations; create schema api_sources; create schema tool_registry; create schema credentials; create schema runtime_fleet; create schema sync; create schema scan;

create table organizations.organization (
  organization_id text primary key, name text not null check (length(name) between 1 and 100), slug text not null, state text not null default 'Active' check (state in ('Active','Closed')),
  created_at timestamptz not null default now(), closed_at timestamptz);
create unique index organization_slug on organizations.organization (lower(slug));
create table organizations.membership (
  organization_id text not null references organizations.organization, user_id text not null, role text not null check (role in ('Owner','Admin','Developer','Security reviewer','Operator','Billing admin','Viewer')),
  created_at timestamptz not null default now(), primary key (organization_id, user_id));
create table organizations.project (
  organization_id text not null references organizations.organization, id text not null, name text not null check (length(name) between 1 and 100), slug text not null, created_at timestamptz not null default now(), archived_at timestamptz,
  primary key (organization_id, id));
create unique index project_slug on organizations.project (organization_id, lower(slug));
create table organizations.environment (
  organization_id text not null, id text not null, project_id text not null, name text not null, slug text not null, type text not null check (type in ('Development','Staging','Production')),
  delivery text not null default 'hosted' check (delivery in ('hosted','private')), disabled boolean not null default false, sync_compatible boolean not null default true,
  verifier_key bytea not null, policy text not null, created_at timestamptz not null default now(),
  primary key (organization_id, id), foreign key (organization_id, project_id) references organizations.project (organization_id, id));
create unique index environment_slug on organizations.environment (organization_id, project_id, lower(slug));

create table api_sources.source (
  organization_id text not null, id text not null, project_id text not null, name text not null, kind text not null check (kind in ('url','file')), address text, approved_origins text[] not null default '{}',
  permission_by text not null, permission_at timestamptz not null, interval_seconds int not null default 60 check (interval_seconds between 60 and 86400), etag text, last_modified text, validated_snapshot text,
  next_check_at timestamptz, last_check_at timestamptz, last_success_at timestamptz, last_state text, last_code text, failures int not null default 0, created_at timestamptz not null default now(),
  primary key (organization_id, id), foreign key (organization_id, project_id) references organizations.project (organization_id, id));
create table api_sources.snapshot (
  organization_id text not null, id text not null, source_id text not null, number int not null, raw_hash text not null, canonical_hash text not null, files bytea not null, origin text not null, report text not null,
  created_at timestamptz not null default now(), primary key (organization_id, id), foreign key (organization_id, source_id) references api_sources.source (organization_id, id), unique (organization_id, source_id, number), unique (organization_id, source_id, raw_hash));
create table api_sources.snapshot_check (
  organization_id text not null, id bigint generated always as identity, snapshot_id text not null, checked_at timestamptz not null default now(), damaged boolean not null default false,
  primary key (organization_id, id), foreign key (organization_id, snapshot_id) references api_sources.snapshot (organization_id, id));
create table api_sources.operation (
  organization_id text not null, snapshot_id text not null, key text not null, position int not null, method text not null, path text not null, title text, outcome text not null check (outcome in ('supported','warned','excluded')), data text, findings text not null,
  primary key (organization_id, snapshot_id, key), foreign key (organization_id, snapshot_id) references api_sources.snapshot (organization_id, id));

create table tool_registry.destination (
  organization_id text not null, id text not null, environment_id text not null, source_id text not null, name text not null, origin text not null, base_path text not null, created_at timestamptz not null default now(),
  primary key (organization_id, id), foreign key (organization_id, environment_id) references organizations.environment (organization_id, id), foreign key (organization_id, source_id) references api_sources.source (organization_id, id), unique (organization_id, environment_id, source_id));
create table tool_registry.credential_ref (
  organization_id text not null, environment_id text not null, name text not null, destination_id text not null, kind text not null check (kind in ('header','query','basic','bearer')), parameter text, created_at timestamptz not null default now(),
  primary key (organization_id, environment_id, name), foreign key (organization_id, destination_id) references tool_registry.destination (organization_id, id));
create table tool_registry.draft (
  organization_id text not null, environment_id text not null, revision int not null default 1, updated_at timestamptz not null default now(), updated_by text not null,
  primary key (organization_id, environment_id), foreign key (organization_id, environment_id) references organizations.environment (organization_id, id));
create table tool_registry.tool (
  organization_id text not null, id text not null, environment_id text not null, source_id text not null, operation_key text not null, name text not null, name_key text not null, name_note text,
  state text not null check (state in ('Discovered','Approved','Quarantined','Disabled','Removed')), snapshot_id text not null, operation text not null, pending_operation text, pending_snapshot_id text, pending_change text,
  risk text not null check (risk in ('read-public','read-sensitive','write','high-impact','unknown')), risk_reasons text not null, risk_decision text, choices text not null default '{}', suspicious text[] not null default '{}', approval text, published_name text, removed_at timestamptz,
  search_text text generated always as (coalesce(operation::jsonb ->> 'summary', '') || ' ' || coalesce(operation::jsonb ->> 'description', '')) stored,
  primary key (organization_id, id), foreign key (organization_id, environment_id) references organizations.environment (organization_id, id), foreign key (organization_id, snapshot_id) references api_sources.snapshot (organization_id, id));
create unique index tool_operation on tool_registry.tool (organization_id, environment_id, source_id, operation_key) where state <> 'Removed';
create unique index tool_name on tool_registry.tool (organization_id, environment_id, name_key) where state <> 'Removed';
create table tool_registry.approval_history (
  organization_id text not null, id bigint generated always as identity, tool_id text not null, action text not null, detail text not null, actor text not null, at timestamptz not null default now(),
  primary key (organization_id, id), foreign key (organization_id, tool_id) references tool_registry.tool (organization_id, id));
create table tool_registry.release (
  organization_id text not null, id text not null, environment_id text not null, number int not null, content text not null, hash text not null, signature text not null, created_at timestamptz not null default now(), created_by text not null, summary text not null,
  primary key (organization_id, id), foreign key (organization_id, environment_id) references organizations.environment (organization_id, id), unique (organization_id, environment_id, number));
create table tool_registry.activation (
  organization_id text not null, id bigint generated always as identity, environment_id text not null, release_id text not null, reason text not null, actor text not null, at timestamptz not null default now(),
  primary key (organization_id, id), foreign key (organization_id, release_id) references tool_registry.release (organization_id, id));

create table credentials.secret (
  organization_id text not null, environment_id text not null, name text not null, version int not null, origin text not null, wrapped_key bytea not null, ciphertext bytea not null, set_by text not null, set_at timestamptz not null default now(),
  primary key (organization_id, environment_id, name), foreign key (organization_id, environment_id) references organizations.environment (organization_id, id));

create table runtime_fleet.access_key (
  organization_id text not null, id text not null, environment_id text not null, name text not null, hash text not null, scopes text[] not null, created_by text not null, created_at timestamptz not null default now(), expires_at timestamptz not null, revoked_at timestamptz,
  primary key (organization_id, id), foreign key (organization_id, environment_id) references organizations.environment (organization_id, id));
create table runtime_fleet.enrollment_code (
  organization_id text not null, id text not null, environment_id text not null, hash text not null unique, hint text not null, label text, state text not null default 'Active' check (state in ('Active','Used','Expired','Cancelled')),
  created_by text not null, created_at timestamptz not null default now(), expires_at timestamptz not null, used_at timestamptz, used_key text, used_request text, runtime_id text,
  primary key (organization_id, id), foreign key (organization_id, environment_id) references organizations.environment (organization_id, id));
create table runtime_fleet.runtime (
  organization_id text not null, id text not null unique, label text, public_key text not null, version text not null, platform text not null, state text not null default 'Active' check (state in ('Active','Revoked','Decommissioned')),
  created_at timestamptz not null default now(), last_contact_at timestamptz, report text, access_version int not null default 0, access_hash text, access_document text, primary key (organization_id, id));
create table runtime_fleet.assignment (
  organization_id text not null, runtime_id text not null, environment_id text not null, revision int not null default 0, acknowledged int not null default 0, last_result text, narrowed text not null default '{}',
  primary key (organization_id, runtime_id, environment_id), foreign key (organization_id, runtime_id) references runtime_fleet.runtime (organization_id, id), foreign key (organization_id, environment_id) references organizations.environment (organization_id, id));
create table runtime_fleet.config_bundle (
  organization_id text not null, runtime_id text not null, environment_id text not null, revision int not null, content_hash text not null, document text not null, created_at timestamptz not null default now(),
  primary key (organization_id, runtime_id, environment_id, revision), foreign key (organization_id, runtime_id, environment_id) references runtime_fleet.assignment (organization_id, runtime_id, environment_id));

create table sync.run (
  organization_id text not null, id text not null, source_id text not null, trigger text not null, state text not null check (state in ('Queued','Fetching','Unchanged','PendingApproval','Published','Failed','Superseded')), code text, summary text, snapshot_id text,
  started_at timestamptz not null default now(), finished_at timestamptz, primary key (organization_id, id), foreign key (organization_id, source_id) references api_sources.source (organization_id, id));

-- Platform tables: they hold identifiers only and are listed in the schema test.
create table platform.idempotency (organization_id text not null, key text not null, content_hash text not null, result text not null, at timestamptz not null default now(), primary key (organization_id, key));
create table platform.runtime_nonce (runtime_id text not null, nonce text not null, at timestamptz not null default now(), primary key (runtime_id, nonce));
create table platform.attempt (kind text not null, subject text not null, at timestamptz not null default now());
create index attempt_recent on platform.attempt (kind, subject, at);

-- Row security on every tenant table, for the owner as well.
do $$ declare t record; begin
  for t in select c.oid::regclass as name from pg_class c join pg_namespace n on n.oid = c.relnamespace where c.relkind = 'r' and n.nspname in ('organizations','api_sources','tool_registry','credentials','runtime_fleet','sync') loop
    execute format('alter table %s enable row level security', t.name); execute format('alter table %s force row level security', t.name);
    execute format('create policy tenant on %s using (organization_id = nullif(current_setting(''effortlessmcp.organization'', true), '''')) with check (organization_id = nullif(current_setting(''effortlessmcp.organization'', true), ''''))', t.name);
  end loop;
end $$;

-- References are checked when the transaction ends, so the order of inserts does not matter.
do $$ declare c record; begin
  for c in select x.conrelid::regclass as t, x.conname from pg_constraint x join pg_namespace n on n.oid = x.connamespace where x.contype = 'f' and n.nspname in ('organizations','api_sources','tool_registry','credentials','runtime_fleet','sync') loop
    execute format('alter table %s alter constraint %I deferrable initially deferred', c.t, c.conname);
  end loop;
end $$;

create function platform.immutable() returns trigger language plpgsql set search_path = pg_catalog as $$ begin raise exception 'This record cannot be changed.' using errcode = '42501'; end $$;
do $$ declare t text; begin
  foreach t in array array['api_sources.snapshot','api_sources.operation','tool_registry.release','tool_registry.activation','tool_registry.approval_history','runtime_fleet.config_bundle'] loop
    execute format('create trigger immutable before update or delete on %s for each row execute function platform.immutable()', t); execute format('create trigger immutable_all before truncate on %s for each statement execute function platform.immutable()', t);
  end loop;
end $$;

-- Lookups that cannot know the tenant yet. They return identifiers only.
create function scan.organization_by_slug(p text) returns text language sql stable security definer set search_path = pg_catalog as $$ select organization_id from organizations.organization where lower(slug) = lower(p) and state = 'Active' $$;
create function scan.organizations_of(p text) returns setof text language sql stable security definer set search_path = pg_catalog as $$ select organization_id from organizations.membership where user_id = p $$;
create function scan.environments() returns table (organization_id text, environment_id text) language sql stable security definer set search_path = pg_catalog as $$ select distinct a.organization_id, a.environment_id from tool_registry.activation a $$;
create function scan.sources_due(p int) returns table (organization_id text, source_id text) language sql stable security definer set search_path = pg_catalog as $$ select organization_id, id from api_sources.source where kind = 'url' and next_check_at <= now() order by next_check_at limit p $$;
create function scan.code(p text) returns text language sql stable security definer set search_path = pg_catalog as $$ select organization_id from runtime_fleet.enrollment_code where hash = p $$;
create function scan.runtime(p text) returns text language sql stable security definer set search_path = pg_catalog as $$ select organization_id from runtime_fleet.runtime where id = p $$;
grant usage on schema organizations, tool_registry, api_sources, runtime_fleet to effortlessmcp_scan;
grant select on organizations.organization, organizations.membership, tool_registry.activation, api_sources.source, runtime_fleet.enrollment_code, runtime_fleet.runtime to effortlessmcp_scan;
do $$ declare f record; begin
  for f in select p.oid::regprocedure as sig from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname = 'scan' loop
    execute format('grant create on schema scan to effortlessmcp_scan'); execute format('alter function %s owner to effortlessmcp_scan', f.sig); execute format('revoke all on function %s from public', f.sig); execute format('grant execute on function %s to effortlessmcp_app', f.sig);
  end loop; execute 'revoke create on schema scan from effortlessmcp_scan';
end $$;

grant usage on schema organizations, api_sources, tool_registry, credentials, runtime_fleet, sync, scan, platform to effortlessmcp_app;
grant select, insert, update, delete on all tables in schema organizations, api_sources, tool_registry, credentials, runtime_fleet, sync to effortlessmcp_app;
revoke update, delete on api_sources.snapshot, api_sources.operation, tool_registry.release, tool_registry.activation, tool_registry.approval_history, runtime_fleet.config_bundle from effortlessmcp_app;
grant select, insert, delete on platform.idempotency, platform.runtime_nonce, platform.attempt to effortlessmcp_app;
grant select on platform.migration to effortlessmcp_app;
