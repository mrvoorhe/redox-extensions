# Redox Extensions In-Game Command Reference

> Written by hand from the plugin's command handlers.  `RedoxExtensions.Tests/CommandReferenceTests.cs` fails when
> a handler gains or loses a command that this reference doesn't list, so keep the two in step.

The chat commands of this plugin: the ones you type (`/re`, `/rf`) and the "foreign" commands other characters send
it through chat (`^use`, `^give`, ...).  Each entry is one line; the feature docs in `docs/design` hold the details.

## Contents

| File | Description |
| --- | --- |
| [re-commands.md](re-commands.md) | `/re` commands (meta control, recording, scheduling, character switching, bank tracking, the agent bridge), `/rf` fellowship commands, and the foreign `^` / `#` / `$` commands other characters send. |
