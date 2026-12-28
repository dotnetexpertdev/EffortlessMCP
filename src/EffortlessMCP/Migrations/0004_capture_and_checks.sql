-- minimum-application-level: 1
-- For a limited time an administrator may keep the inputs of calls outside production. The database refuses it for production as well.
alter table organizations.environment add column capture_until timestamptz, add column capture_by text, add column capture_hide text[] not null default '{}', add column capture_ended boolean not null default false;
alter table organizations.environment add constraint capture_not_in_production check (type <> 'Production' or capture_until is null);
create table organizations.captured_call (
  organization_id text not null, environment_id text not null, correlation_id text not null, tool text not null, arguments text not null, at timestamptz not null, expires_at timestamptz not null,
  primary key (organization_id, environment_id, correlation_id), foreign key (organization_id, environment_id) references organizations.environment (organization_id, id));
create index captured_call_expiry on organizations.captured_call (organization_id, environment_id, expires_at);

-- What the last test of a stored credential showed. It belongs to that one value and goes when the value changes.
create table credentials.secret_check (
  organization_id text not null, environment_id text not null, name text not null, result text not null check (result in ('accepted','rejected','unreachable','unproven')), code text, message text not null, tool text not null, checked_by text not null, checked_at timestamptz not null default now(),
  primary key (organization_id, environment_id, name), foreign key (organization_id, environment_id, name) references credentials.secret (organization_id, environment_id, name) on delete cascade);

do $$ declare t text; begin
  foreach t in array array['organizations.captured_call', 'credentials.secret_check'] loop
    execute format('alter table %s enable row level security', t); execute format('alter table %s force row level security', t);
    execute format('create policy tenant on %s using (organization_id = nullif(current_setting(''effortlessmcp.organization'', true), '''')) with check (organization_id = nullif(current_setting(''effortlessmcp.organization'', true), ''''))', t);
    execute format('grant select, insert, update, delete on %s to effortlessmcp_app', t);
  end loop;
end $$;
