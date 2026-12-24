Run one command on every character of an account in turn, switching between them, and survive client crashes along
the way.

## Usage

| Command | Effect |
|---|---|
| `/re rotation start <run cmd> \| <final cmd> \| <main> \| <char> ...` | Start a rotation on `<main>` (the character you are on) |
| `/re rotation done` | The current character's run is over: switch to the next one |
| `/re rotation status` | Where the rotation is, each character's tries, done or skipped |
| `/re rotation stop` | Forget the rotation (nothing else is changed) |

Example, a meta that runs a quest meta on three characters and then sends the main farming:

```
/re rotation start /vt meta load RunQuest | /vt meta load Farm | Rexford | Wexley | Valdor
```

`RunQuest` does its job and ends with `/re rotation done` (in a chat action, or a `chatbox[]` expression).
The rotation turns the meta on, runs `<run cmd>` and starts VT on each character; after the last one it switches back
to `<main>` and runs `<final cmd>` the same way.

## Crashes

Switching characters is where clients crash most.  A launcher such as ThwargLauncher restarts the client and logs in
a character (usually the main), and everything the client knew is gone.  So the rotation keeps its state in a file,
`<install>\Logs\rotation\<server>-<account>.json`, written before every step, and about 10 s after every login
(after VT, UB and the launcher's own startup commands) the plugin reads it:

* the character whose turn it is logged in: run it;
* another character logged in (the launcher's choice after a crash): switch to the one whose turn it is;
* every character is done: switch to `<main>`, or on `<main>` run `<final cmd>` and delete the file.

Each switch to a character, and each run on it that no switch led to (a crash mid-run on the main), is a try.  After 2
tries a character is skipped for this rotation.  A run that hasn't sent `done` after 30 minutes is stopped (`/vt
stop`) and skipped.  A character that dies during its run carries on with it: 15 s after the death (Decal's Death event)
the rotation sends `/vt start`, as a death can stop VT.  The run command decides what to do next (try something else, or
send `done`).  The third death in one run skips the character.  A switch that didn't happen at all (still the same
character 2 minutes later, no crash) is tried again, which counts a try.  Switching back to `<main>` at the end gets 2 tries too; then the rotation is dropped without
the final command.  A `done` from a character whose turn it isn't (e.g. a meta resumed by VT after a crash) is ignored.
A file with no step for 90 minutes is stale: the next login deletes it and does nothing.  An unreadable file is deleted.

The run command should be safe to run again: after a crash the character runs it from the start.

Things to know:

* Any login on the account while a rotation is active is taken over by it, even one by hand: `/re rotation stop`
  first to log in a character for something else.
* A plugin reload (`rectl dev`) is not a login: the rotation carries on untouched.
* The commands are split on `|`, so neither the run nor the final command can contain one.

## Design

* The rules are pure (`Core/Rotation.cs`, `RotationRules`, unit-tested in `RotationTests.cs`); the file is
  `RotationFile`; `Actions/RotationActions.cs` does the game side.  Switching uses `/re switch` (Feature-SwitchCharacter.md)
  without a handoff command: the rotation's login check does the handing off.
* The watchdogs (turn limit, switch check) and the login delay are the rotation's own `System.Threading.Timer`s,
  cancelled in `CloseDown`.  Not `QueueDelayedAction`, which sleeps on the plugin's one background thread (a
  30-minute sleep would block everything else queued there), and not `DelayedContinuation`, whose timers outlive the
  plugin and would fire into the next character's session.  A crash drops them; the next login starts a new try.
