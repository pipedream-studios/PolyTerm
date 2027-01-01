# Tab status

Some programs, such as Claude Code, tell the terminal what they are doing. PolyTerm then shows a small icon in
front of the tab's title, so a glance at the tabs shows which ones are busy and which ones need you.

| Icon | The program is |
| --- | --- |
| Half circle, turning slowly (a ring with a gap in themes with outline icons) | Working |
| Amber mark | Waiting for you: for permission, an answer or a sign-in |
| Green tick | Finished |
| Red cross | Failed |
| Faint dot | At rest, or finished/failed and you have seen it |

- **Point at the icon** for the state in words, how far along it is, and the program's own message, if it sent them.
- **The tick and the cross go** when you select the tab. If the tab is already selected but another app is in front,
  they go when you come back to PolyTerm.
- **It works in any tab,** also one you haven't opened yet or have given a name of your own. In
  [multiview](multiview.md) the icon is in the tile's title too.
- **A tab whose program says nothing** looks as it always has.
- **With animations turned off** in the system's settings, the working icon stands still. That is **Reduce motion** on
  macOS, **Animation effects** on Windows and **Reduce Animation** in GNOME; a change shows at once. Other Linux desktops need
  a desktop portal that offers either setting.
- **Screen readers** get the state with the tab's name: "web-1, waiting for your permission". They are also told when a
  tab that isn't selected starts waiting for you, finishes or fails.

## If the icon doesn't show, or doesn't go

- **The program has to support it.** It uses program status, `OSC 7501`
  ([the protocol](https://www.superlogical.com/rex/docs/build/program-status)). Programs that only send progress,
  `OSC 9;4`, show as working or failed.
- **Inside tmux and screen** nothing shows by default, because they don't pass the reports on.
- **Over SSH to a Windows computer, Claude Code shows nothing.** It asks first whether the terminal supports this, and
  that computer's Windows drops PolyTerm's answer. Programs that report without asking do show. Local shells on Windows
  aren't affected, because PolyTerm brings a newer console layer for them. If that can't run on your computer, PolyTerm
  uses Windows' own, and Claude Code shows nothing there either. The log then says "console layer doesn't work here".
- **If a program crashes while it is working,** the icon goes about a second later in a local shell on macOS and Linux,
  and at the next prompt anywhere the shell marks its prompts (fish does). Otherwise it can stay: over SSH, in a local
  shell on Windows, or when the program ran in a shell started from another shell. Right-click the tab and choose
  **Clear Status**. A tick or a cross stays until you have seen it, or choose Clear Status.

## Trying it from a script

```sh
printf '\033]7501;state=working:progress=40\007'   # or blocked, done, error, idle
printf '\033]7501;state=clear\007'
```

## How it works

```
TerminalEmulator     OSC 7501, 9;4, 133;A -> ProgramStatusRecords: the protocol's limits, one record per ID
  TerminalStatus     follows a channel's emulator, and makes it if no surface has shown the tab yet;
                     clears the status once the shell has the terminal back (tcgetpgrp)
    TabStatus        on the UI thread: the state to show, and whether a result has been seen
      TabStatusIcon        the icon, from the icon set (tab.*), coloured by the theme
      TabStatusAnnouncer   what screen readers are told, at most once every 5 s for a tab
```

- **Several records:** a program can report for its parts too. The tab shows the one that most needs you: waiting,
  then failed, working, finished, at rest.
- **Reports are untrusted.** One that breaks a limit is dropped whole. Messages are shown as plain text, cut to 200
  characters, without invisible or direction-changing characters.
- **The working icons turn twice a second on one timer,** which stops when none is on screen. `SystemAnimations` is
  asked at each step whether animations are off. The cost goes by how often the window is redrawn, not by the number of
  icons.
