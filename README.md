# MacroMover

Dalamud API 15 plugin that keeps hotbar macro references in sync after macro slots move.

## Commands

- `/mm register` - record the current macro state and hotbar macro references.
- `/mm update` - update hotbar references after macro slots move.
- `/mm report` - print diagnostic information.
- `/mm` - print current status.

## Build

```sh
dotnet build src/MacroMover/MacroMover.csproj -c Release
```
