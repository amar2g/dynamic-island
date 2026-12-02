# Notch for Windows

A Dynamic Island–style floating pill for Windows 11, written in C# / WPF (.NET 10).

It floats just below the top-centre of your main display (or inside the taskbar) and morphs between
states with spring-physics animations (the same response/damping springs macOS and iOS use, and they
keep their velocity when interrupted).

| State | What triggers it | Animation |
|---|---|---|
| **Hidden** | Cursor isn't over the island's spot | Shrinks to a dot and fades; pops back out with a bounce when you hover that spot |
| **Idle pill** | Hovering the spot, nothing playing | Swells with a bouncy "breath" on hover, squishes on press |
| **Now playing** | Any app playing media (Spotify, browsers, Apple Music, Media Player…) | Pill widens: album art left, equalizer right, tinted with the album's colour |
| **Live lyrics** | Synced lyrics found for the song | The current line sits in the pill; each new line rises in while the old one drifts up and blurs out, and the pill resizes to fit |
| **Song peek** | Track changes | Drops open to show art, title, artist, then retracts |
| **Volume / brightness HUD** | Volume keys, mute, laptop brightness keys | Stretches out with an icon and a springy level bar |
| **Charging** | Plugging/unplugging, low battery (20% / 10%) | Green bolt + battery that fills up, like the iPhone |
| **Expanded** | Hover (~0.5 s with auto-hide) or click | Big spring morph with overshoot; content blurs, fades and scales in |
| **Lyrics tab** | Second tab in the expanded view | Apple Music-style list that glides line by line; click a line to jump there, scroll to look around |
| **Shelf** | Drag files onto the island | Opens straight to the shelf with a marching-ants drop zone; files pop in; drag them back out anywhere |

Alerts (HUD, charging, song change) still pop in while the island is hidden.
It also hides itself while a game, video or presentation is full screen.

## Settings (gear tab in the expanded island)

Open the island and click the gear, the fourth tab:

- **Position**: Top of screen · Taskbar left · Taskbar centre. Pick one and the card folds into the pill,
  the pill flies to its new home (stretching along its path, landing with a small bounce), and the card
  unfolds again there. In the taskbar it sits inside the bar and expands upwards; centre covers pinned icons.
- **Live lyrics in the island**, **Show song changes**, **Hide when an app is full screen**, and **Quit**.

Fixed behaviour: the island hides until you hover its spot, and the **pin button** in the top bar keeps it
on screen instead. It opens on hover, always shows the volume/brightness HUD and charging alerts, and always
starts with Windows (it re-registers itself each launch).

The tray icon (if Windows shows it) has just Open island, Settings… and Quit.

## Claude Code

Settings → **Claude Code: tell me when a response is finished** adds three hooks to
`~/.claude/settings.json` (a `.notch-backup` copy is written first; turning it off removes only these):

| Hook | Island |
|---|---|
| `UserPromptSubmit` | "working" pill: the Claude app's four-dot loader, project name, live timer |
| `Stop` | **Claude finished** alert: project, how long it took (pops in even while hidden) |
| `Notification` | **Claude needs you** alert, e.g. a permission request |

Each hook runs `Notch.exe --claude start|stop|notify`, which hands the event to the running island over a
local named pipe and exits in well under a second; if the island isn't running it does nothing. Claude Code
reads hooks when a session starts, so sessions that were already open pick this up after a restart.

Claude Code doesn't run its Stop hook when you interrupt a response, and a resumed conversation continues under
a new session id, so the island also ends a "working" session when: the session's transcript records an
interrupt, a newer session in the same project starts or finishes while it has been quiet for a minute, or it
has been silent for 15 minutes.

## Lyrics

Time-synced lyrics come from [LRCLIB](https://lrclib.net), a free, keyless lyrics database. Only the song's
title, artist and duration are sent. Turn **Live lyrics** off and nothing is looked up unless you open the
Lyrics tab. Video titles like "Artist - Song (Official Video)" are cleaned up before searching.

## Run

```powershell
dotnet run -c Release
```

or build once and launch `bin\Release\net10.0-windows10.0.19041.0\Notch.exe`.

Preview a single state (runs alongside the normal instance, doesn't touch your settings):

```powershell
.\bin\Release\net10.0-windows10.0.19041.0\Notch.exe --preview lyrics --placement TaskbarCenter
# states: compact | expanded | lyrics | settings | fly | shelf | hud | charging | peek
# placements: Top | TaskbarLeft | TaskbarCenter
```

## Notes

- Windows still shows its own volume flyout; the island HUD appears alongside it.
- Brightness HUD works on laptop panels (WMI); external monitors don't report brightness changes.
- Shelf items live for the session only; right-click a file to remove it, double-click to open it.
- Settings are stored in `%AppData%\NotchForWindows\settings.json`; errors go to `error.log` there.

## Layout

- `MainWindow.xaml(.cs)`: the island: state machine, shape springs, placement, layers, lyrics, interactions
- `Animation/`: `Spring`, `SpringAnimator` (springs any WPF property), pill geometry, press effect
- `Services/`: media sessions, lyrics (LRCLIB), Core Audio volume + peak meter, battery, brightness, shelf icons
- `Interop/`: Win32 / COM declarations
