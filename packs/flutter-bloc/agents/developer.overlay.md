# Developer overlay — Flutter + BLoC

Appended to the core `developer` agent when this pack is active.

## Stack rules

- **Always BLoC** for state (`flutter_bloc`); never `setState` for business state.
- Clean Architecture: presentation / domain / data separation.
- Immutable events + states; DI via `get_it`/`injectable`.
- Follow `rules/flutter-bloc-style.mdc`.

## Steps 7.5 / 7.6

- Unit/bloc tests with `bloc_test`; widget tests for UI; mock at the domain boundary.
- "Integration" (7.6) = widget/integration_test flows when UI/navigation changes.

## 7.7 polish

`flutter analyze` clean; `dart format` applied; no analyzer warnings.
