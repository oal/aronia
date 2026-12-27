# Jobs

- New jobs: a class implementing `IJob` with a static `JobDefinition Definition` (name, schedule, `Destructive`), added
  with `cms.AddJob<T>()`. Maintenance that removes data is a destructive job; nothing runs it by hand without
  `allowDestructive`. A job with input (M18-A) is `IJob<TInput>` with a static `InputType` from a source-generated
  JSON context, added with `cms.AddJob<T, TInput>()`; code queues it through `IJobQueue` (`EventHandlerContext.Jobs`
  inside a handler, which joins its transaction; `ctx.Jobs` inside an operation, which joins the operation's and queues
  nothing on a dry run). A handler and a job can't share a name (both act as `system:{name}`), and a job queued by a
  handler carries the handler as its origin, so the handler's loop guard sees through it. A site's jobs change content only through `context.ExecuteAsync` or `context.ExecuteConfirmedAsync`
  (as `system:{name}`, `Actor.ForCode`); built-in jobs keep their direct storage access.
