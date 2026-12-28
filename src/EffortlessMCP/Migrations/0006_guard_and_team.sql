-- minimum-application-level: 1
-- Rules that apply at once and are not part of a release. What exists keeps working as before; the application gives new environments safer values.
alter table organizations.environment
  add column approvals text not null default 'off' check (approvals in ('off','high-impact','writes')),
  add column mask_personal boolean not null default false, add column mask_fields text[] not null default '{}',
  add column tool_search text not null default 'off' check (tool_search in ('off','auto','on')),
  add column per_user boolean not null default false;

-- How a new token is fetched. Null: the stored secret is sent as it is. Never holds a secret itself.
alter table credentials.secret add column renewal text;
-- The person a key belongs to. Null: a shared key.
alter table runtime_fleet.access_key add column user_id text;

-- One exact request that waits for a person. The request is encrypted, and deleted as soon as somebody decides.
create table organizations.call_approval (
  organization_id text not null, id text not null, environment_id text not null, hash text not null, tool_id text not null, tool_name text not null, risk text not null, principal_id text not null, person text,
  sealed bytea, state text not null default 'Pending' check (state in ('Pending','Approved','Denied','Used')), created_at timestamptz not null default now(), expires_at timestamptz not null, decided_by text, decided_at timestamptz,
  primary key (organization_id, id), foreign key (organization_id, environment_id) references organizations.environment (organization_id, id) deferrable initially deferred);
create index call_approval_open on organizations.call_approval (organization_id, environment_id, state, expires_at);

-- Who called what, when, and who allowed it. No inputs and no answers.
create table organizations.call_record (
  organization_id text not null, id text not null, environment_id text not null, at timestamptz not null, tool_id text not null, tool_name text not null, risk text not null, principal_id text not null, principal_kind text not null, person text,
  origin text not null, outcome text not null, code text, backend_status int, attempts int not null, milliseconds bigint not null, release int not null, approved_by text,
  primary key (organization_id, id), foreign key (organization_id, environment_id) references organizations.environment (organization_id, id) deferrable initially deferred);
create index call_record_at on organizations.call_record (organization_id, environment_id, at);

create table tool_registry.question (
  organization_id text not null, id text not null, environment_id text not null, text text not null, expected text not null, created_by text not null, created_at timestamptz not null default now(),
  primary key (organization_id, id), foreign key (organization_id, environment_id) references organizations.environment (organization_id, id) deferrable initially deferred);

do $$ declare t text; begin
  foreach t in array array['organizations.call_approval', 'organizations.call_record', 'tool_registry.question'] loop
    execute format('alter table %s enable row level security', t); execute format('alter table %s force row level security', t);
    execute format('create policy tenant on %s using (organization_id = nullif(current_setting(''effortlessmcp.organization'', true), '''')) with check (organization_id = nullif(current_setting(''effortlessmcp.organization'', true), ''''))', t);
    execute format('grant select, insert, update, delete on %s to effortlessmcp_app', t);
  end loop;
end $$;
revoke update on organizations.call_record from effortlessmcp_app;

-- Accounts belong to a person and not to an organisation. A creator may make organisations.
create table platform.account (email text primary key check (email = lower(email)), password_hash text not null, stamp text not null, creator boolean not null default false, created_at timestamptz not null default now(), changed_at timestamptz not null default now());
create table platform.invitation (hash text primary key, email text not null, creator boolean not null default false, organization_id text, role text, created_by text not null, expires_at timestamptz not null);
grant select, insert, update, delete on platform.account, platform.invitation to effortlessmcp_app;
