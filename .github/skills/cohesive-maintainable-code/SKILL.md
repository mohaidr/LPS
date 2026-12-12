---
name: cohesive-maintainable-code
description: Write and review simple, maintainable LPS frontend and backend code. Use when adding features, extracting helpers or components, sharing validation or business rules, avoiding duplicated logic, changing boundaries between the UI, services, and engine, or choosing design patterns. Covers high cohesion, low coupling, DRY, and the project's Domain-Driven Design (DDD) structure. Reuse suitable existing code, preserve behavior, and test the result.
---

# Simple, maintainable code

## Purpose

Make the requested change easy to understand and safe to maintain. Work with the
existing LPS design. Do not rewrite unrelated code to fit a preferred pattern.
Also follow the API, testing, and performance skills when they apply.

## Four ideas, in plain English

- **High cohesion:** keep related data and work together; give each part one clear job.
- **Low coupling:** use only the data and services a part needs, so changes in
  one part are less likely to affect others.
- **DRY (Don't Repeat Yourself):** write shared rules once and reuse them.
  Do not combine unrelated code just because it looks similar.
- **DDD (Domain-Driven Design):** keep rules about plans, rounds, iterations, and
  requests with their domain models, separate from screens and network details.

## How to work

### 1. Understand the current behavior

- Find the relevant code, its callers, and related tests. Check nearby validation,
  object creation, lookup functions, and helpers before adding new logic.
- Check inputs, outputs, how long data is kept, which source or rule wins in a
  conflict, processing order, errors, and cancellation.
- Decide whether the request changes engine behavior or only exposes an existing
  feature through a UI or API. Do not change engine behavior by accident.
- Understand a design pattern before extending it. A class name alone is not
  proof of a pattern. Read the relevant example, not the whole codebase.

### 2. Keep the change focused

- Give each component, service, or helper one clear job. Keep its related data
  and operations together.
- Pass only what a part needs, not the whole application context.
- Let editors handle their own controls. If tabs edit the same draft, keep one
  copy in their closest shared parent and build each view from it.
- Keep temporary action data, saved settings, and live run data separate. Share
  data only where needed and only for as long as needed.
- Reuse existing interfaces. Add a new interface or layer only for a real need,
  such as different implementations, separation, or startup and cleanup.
- Add helpers for meaningful operations or shared rules, not just shorter methods.
  A little repeated setup can be clearer than a helper with many flags and callbacks.
  Do not build a general-purpose framework for one feature.
- Share validation, value conversion, priority rules, method registration, and
  lookups by name or alias (alternative name). Have previews and runs reuse engine logic.

### 3. Respect the LPS design

- Use existing domain models, commands, and validators. Change domain data through
  its methods; do not bypass validation or expose internal collections for UI convenience.
- Keep API endpoints focused on requests and responses. Put reusable rules in the
  right domain code, service, or helper, not controllers or UI event handlers.
- Keep API formats and Workspace screen state out of the domain. Keep concrete
  HTTP, file, and storage work in infrastructure services; the domain must not
  depend on their implementations.
- An aggregate is a group changed as one unit through its root. Choose that group
  by the rules that must stay valid together, not just parent/child links.
  LPS markers do not enforce every DDD rule. Read the
  [aggregate notes](lps-examples.md#plans-requests-and-validation) before changing
  those boundaries; redesigning them needs a separate, agreed change.
- Pass services through constructors and register implementations in startup.
  Make dependencies clear. Avoid hidden service lookups and global values that
  unrelated code can change.
- Follow suitable project and .NET/React practices. Do not copy existing bugs,
  introduce patterns just to use them, or rewrite unrelated code to fit textbook DDD.
  Explain any needed departure from the existing design.

### 4. Make the code and failures clear

- Use names that explain what the code does, including important lookup and
  priority rules. Avoid flags that are unclear where they are used.
- Keep proper types and input checks. Avoid unnecessary casts and objects with
  unclear fields.
- Use existing validation and error handling. Keep field paths so the UI can
  find the right control.
- Catch only errors you can handle. Never hide failures with empty strings,
  silent defaults, or results that look successful.
- Pass cancellation through async calls so work can actually stop.
- Improve unclear names or structure first. Comment only a reason or constraint
  that is still not obvious.

### 5. Check the actual result

- Add a few focused tests that would fail without the change. Test what a user
  or caller can observe, not private helper names or copied implementation details.
- Cover relevant conflicts, how long state lives, bad input, and saved data.
  Do not retest unrelated framework behavior.
- If you change how values are resolved or requests are built, check the actual
  outbound requests. Confirm that bad input does not send a request.
- Use existing targeted tests, builds, and lint commands. Do not add tools or
  extra layers just to test a straightforward change.
- Update related documentation when behavior or expected inputs and outputs change.

## Code examples, when needed

Read only the relevant section of [LPS code examples](lps-examples.md).
It explains the actual implementations, their useful pattern names, and their
limits. These are references, not patterns to add to every change.

## Before finishing

- [ ] Existing behavior and relevant examples were checked.
- [ ] Each part has one clear job, with only necessary dependencies.
- [ ] Shared rules are reused; tabs editing the same draft share one copy.
- [ ] Domain rules, errors, cancellation, and intended behavior are preserved.
- [ ] Targeted checks verify the requested result; related documentation is updated.
