-- minimum-application-level: 1
-- The release that last reduced who may use a tool. Older releases never offer that tool again. 2147483647 means "until the next release".
alter table tool_registry.tool add column narrowed_at integer;
