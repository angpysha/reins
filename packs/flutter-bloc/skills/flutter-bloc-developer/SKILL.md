---
name: flutter-bloc-developer
description: Load when the task touches pubspec.yaml or Dart code, for Flutter BLoC stack rules, bloc_test testing and analyze/format polish.
applies_to: [implement, review]
---

# Developer module — Flutter + BLoC

Also honour `.agents/instructions/` (see core **Project instructions** / 
`rules/project-instructions.mdc`) for repo-specific conventions beyond this pack.

## Stack rules

- **Always BLoC** for state (`flutter_bloc`); never `setState` for business state.
- Clean Architecture: presentation / domain / data separation.
- Immutable events + states; DI via `get_it`/`injectable`.
- Follow `rules/flutter-bloc-style.mdc`.

## Card of a repo

With a `Repo:` line in the brief the build, test and format commands of the brief replace the ones named here. Run the
tools below in the folder of that repo.

## Steps 7.5 / 7.6

- Unit/bloc tests with `bloc_test`; widget tests for UI; mock at the domain boundary.
- "Integration" (7.6) = widget/integration_test flows when UI/navigation changes.

## 7.7 polish

`flutter analyze` clean; `dart format` applied; no analyzer warnings.
