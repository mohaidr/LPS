---
name: compact-consistent-ui
description: Build compact, consistent, accessible LPS frontend interfaces. Use when adding or changing editors, forms, tabs, tooltips, buttons, action placement, or responsive layouts for different screen sizes. Reuse existing styles, keep actions close to their content, put optional details in tooltips or expandable sections, and share data between tabs without making the UI harder to use.
---

# Compact, consistent UI

## Purpose

Make screens easier to scan and use. Reuse the application's existing look.
Compact means less wasted space and repeated content, not smaller text,
crowded controls, or hidden important information.

Use this skill when designing, building, or reviewing the UI. Also use
`cohesive-maintainable-code` when changing what components do or how they share
data. Do not redesign screens outside the requested change.

## Steps

### 1. Look at the existing interface first

- Look at nearby controls, shared components, CSS style variables, and screen-size
  rules before adding markup or styles.
- Reuse existing backgrounds, fonts, spacing, keyboard focus styles, and icons.
  Keep the default page background unless the requested design needs a change.
- Check which data belongs to the plan, selected item, workflow, or display
  settings. Keep those separate when changing the layout.

### 2. Keep actions close to what they affect

- Put a section's Add button beside its heading and count, not far away in
  another part of the screen.
- Keep row actions with their row. Put field actions inside or beside their field.
- Use tabs for different tasks or groups of editing controls. Use expandable
  sections for less important details within a task.
- Keep one shared draft when workflows edit the same data. Moving a control to
  another tab must not create a second copy of that data.
- Avoid decorative panels, repeated headings, and help paragraphs that do not
  make the screen easier to understand.

### 3. Keep important text visible

- Keep field labels, important limits, errors, and important effects of an action
  visible. A tooltip must not be the only way to understand a required input,
  fix an error, or learn that an action deletes or loses data.
- Use short tooltips near the relevant control for extra explanations, syntax
  examples, and optional details.
- Reuse the existing tooltip component. It must work with keyboard focus as
  well as mouse hover. Give its trigger a clear label that screen readers can read.
- Give icon-only buttons a name that screen readers can read. Hide decorative
  icons from screen readers. An icon or built-in `title` tooltip alone is not enough.
- Explain something once, near the controls that share it. Do not repeat the
  same text in a paragraph, tooltip, and several tabs.

### 4. Keep existing behavior when changing the layout

- Keep unsaved edits, selections, and existing responses when switching tabs,
  unless the request says otherwise.
- Keep display choices, such as masking a value, separate from saved settings.
  Masking only hides a value on screen. It does not encrypt it or change what
  gets submitted or exported.
- Keep imported settings that the current editor does not manage.
- If validation fails, open the correct tab or item and show the invalid field
  before focusing it.
- Make it clear why a control is disabled or an action is loading. Keep a cancel
  option when the operation supports cancellation.

### 5. Check the real screen, not just the tests

- Run the smallest existing tests covering changed behavior.
- Check the actual UI at desktop and narrow/mobile widths, including relevant
  sidebar states. Check just above and below widths where the layout changes.
- Look for unwanted horizontal scrolling, cut-off labels, overlapping actions,
  hard-to-read values, and input text hidden by buttons inside fields.
- Try keyboard navigation, focus, tooltips, and fixing validation errors.
- When exact spacing or position matters, measure the actual element positions
  and sizes. Passing a component test does not prove that the layout looks right.
- Do not start a real load test just to inspect the UI. Use isolated test data
  and harmless request targets. If needed, mock only the step that starts a run.

## Examples of what to do

| Instead of | Prefer |
| --- | --- |
| An Add button far from its section | Keep the heading, count, and Add button together |
| A permanent paragraph explaining variable syntax | Put a short tooltip beside the variables heading |
| An error shown only in a tooltip | Show the error and focus the affected control |
| A new contrasting panel around existing fields | Keep the existing page background and control styles |
| Separate request drafts for API and load-test tabs | Share one draft; keep each tab's display choices separate |
| Smaller controls to fit a narrow screen | Wrap or rearrange rows without making controls harder to use |

## LPS examples

Read these when they are relevant. Reuse the useful parts instead of copying a
whole component:

- [WorkspaceTip](../../../lps-dashboard/src/workspace/WorkspaceTip.js):
  shared tooltip component.
- [VariablesPanel](../../../lps-dashboard/src/workspace/VariablesPanel.js):
  groups variable and environment editing while the parent owns the selection.
- [Workspace styles](../../../lps-dashboard/src/workspace/workspace.css):
  shared style variables, compact actions, and layouts for different screen sizes.

The dashboard usually lives in a separate repository inside the LPS folder. If
those files are missing, use similar nearby examples. Do not assume the paths exist.

## Before finishing

- [ ] Existing styles and the page background are preserved.
- [ ] Actions are close to the content they affect.
- [ ] Extra help uses keyboard-accessible tooltips without hiding important text.
- [ ] Shared data has one owner; display-only choices stay in the relevant component.
- [ ] Tab switching, imported settings, and focus after validation errors still work.
- [ ] Relevant screen sizes and interactions were checked.
