# Fork notes — `feed-overlay` branch

Fork of [YusufOzmen01/kikitan-translator](https://github.com/YusufOzmen01/kikitan-translator)
(`upstream` remote). This branch adds a VRCT-style in-memory translation feed
and a native Windows UI, without touching the speech/translation backend.

## What changed

**New: `KikitanTranslator.Uno`** — Uno Platform 7 host (.NET 10), no
webview/WebView2 (upstream's `KikitanTranslator.Photino` project is
untouched and still builds). It replaced the WinForms host outright in
the Uno migration (2026-11-24); the `KikitanTranslator.WinForms`
project is deleted. One head: WinAppSDK (`net10.0-windows10.0.19041`,
native WinUI 3, self-contained deployment — the Windows App Runtime
DLLs ship in the folder, so users install nothing), picked after the
issue #1 benchmark (67.4 vs 206.6 MiB private working set idle against
the Skia head; managed heap only 4.8 vs 18.5 MiB, so the gap is native,
not GC). The Skia Desktop head was deleted outright (2026-11-26): the
app is Windows-only, so there is no cross-platform head to keep. No
single-file for WinAppSDK (unsupported), so the zip holds loose files.
`AppEngine` also logs a `[MEMORY]` line at startup and every 60s (GC
heap, working set, private bytes) from the same benchmark work.

- `Platforms/Windows/WindowsStartup.cs` — entry point: the fork setup
  (mutex, config dir, logging, first-run language, `AppEngine`
  creation) run from the `App` constructor, since WinUI startup is
  generated. `MainWindow.Closed` disposes the engine.
- `App.xaml.cs` — `OnLaunched` sets `AppWindow.TitleBar.PreferredTheme`
  to `UseDefaultAppMode`: the title bar is drawn by DWM, not WinUI, and
  Windows defaults it to light, so it never follows the app theme on its
  own. Following the Windows app-mode setting needs no theme-change
  handler (Win11 only in practice; guarded by
  `IsCustomizationSupported`).
- `AppEngine.cs` — pipeline orchestration, mirrors upstream `Photino/Manager`
  (same recognizers/translators/capture, chatbox + OSC outputs, mic fallback
  watcher, overlay process launch). Translator choice is Google (0) or Groq
  (1) only — the Gemini translator was never implemented upstream
  (`GeminiStub.Translate` returns `""`), so it was removed from the
  translator dropdown (a saved `2` falls back to Groq in the UI and to
  Google in `CreateTranslator`); Gemini stays in the recognizer list, whose
  `Recognizers/Gemini.cs` is a real 236-line Live implementation, and the
  Gemini API key box stays for it. Adds the translation feed as a plain
  `IOutput` (`Custom`) on both mic and desktop pipelines, and pushes feed
  frames to the overlay through the `kiku-feed` pipe. Own mic is always
  in the feed. The feed outputs also surface live (interim) text through
  `LiveFeedUpdated` — one provisional entry per side, cleared when its final
  lands. Cloudflare Workers AI can translate stable interim prefixes for
  Bing recognition; final translations keep using the selected Google or
  Groq translator. The live desktop entry reaches the overlay separately
  from `TranslationFeed`. The feed cap follows `log_max_entries`.
- `TranslationFeed.cs` — thread-safe in-memory ring buffer (cap from
  `log_max_entries`, default 200, like VRCT: no persistence). Own mic
  and incoming speech are both in the feed now — the `feed_show_own`
  opt-in is gone.
- `FeedPipeWriter.cs` — JSON over a named MMF (`kikitan-pipe` is upstream's
  legacy single-message pipe; `kiku-feed` is new and carries entries +
  overlay config). The config carries `running` (the engine state): the
  overlay only shows while it is true. Stop pushes a false frame that
  hides everything, and while stopped a typed message or a settings
  tweak can't pop an overlay open; Start re-shows it if the feed has
  entries, so a settings restart doesn't leave it hidden. The desktop
  overlay also stays closed while SteamVR is running when
  `desktop_overlay_hide_when_steamvr` is on (default true, like upstream
  kikitan) — checked fresh on every push via the `vrserver` process, so
  starting/stopping SteamVR mid-session takes effect on the next frame.
  The toggle is in the Desktop overlay section. The desktop frame
  shrinks to content: `FeedRenderer.DrawFeedOnCanvas` takes a
  `shrinkToContent` flag (desktop only) that sizes the canvas to the
  longest line plus padding (240–2000px), so short text gets a narrow
  window instead of a half-screen-wide empty one; long text still wraps
  at the max width. VR anchors keep the full 2000 width — their overlay
  width is fixed in meters and the height follows the texture aspect
  ratio, so a narrower texture would make the text bigger in VR.
  `Form1` draws the frame at a fixed scale (half the screen per 2000px
  of canvas), so the text stays the same on-screen size as the window
  shrinks; a wider-than-max image (legacy 4000px frames) still caps at
  half the screen.
- `MainPage.xaml` + `MainPage.xaml.cs` — settings UI (languages,
  recognizer, separate final and interim translators, mic, VRChat/chatbox
  options, API credentials, overlay
  settings) bound to the shared `AppConfig` (`%APPDATA%/Kikitan Translator/config.json`, same file as
  upstream), plus a live feed list: a virtualized `ItemsRepeater` with one
  entry per message (timestamp + speaker + transcription/translation lines,
  incoming blue, own mic green), newest first — new entries go on top, so
  there is no auto-scroll at all. Bottom-pinning was tried and dropped:
  the ItemsRepeater virtualizes, so a new item below the viewport is only
  estimated — a translation wrapping to two lines measures taller than the
  estimate, and one scroll lands short of the real bottom (clipping the
  last line) and the stick flag goes false, so nothing re-scrolls; and
  every interim update fired a scroll that fought a manual scroll.
  WinUI itself has the same bugs open (ChangeView clamping to a stale
  extent, #10354; size changes breaking scrolling, #9584; extent
  estimates, #9308), so newest-on-top is the fix, not another ChangeView
  tweak. The overlay still renders chronological (oldest first) — the
  flip is the log view only. The original (transcription)
  line renders at 0.8x the log font size, so the translation is the
  primary line. In-progress speech shows as
  one provisional entry per side, dimmed with a trailing "…" (Bing/Gemini
  interims; Groq has none), replaced by the final when it lands.
  A ›/‹ chevron on the divider hides the feed (the log) so the settings
  take the whole window (and back). The chevron is a plain element, not a
  Button — a Button swallows PointerPressed for its own click handling,
  which killed both the tap and the drag. Press and drag it to resize the
  settings column, tap it to hide/show the log; the 20px strip stays
  grabbable by touch either way.
  One scrolling page of VRCT-style collapsible sections instead of tabs,
  split into three views in the same window: Main (Control, Languages —
  all start expanded), Overlay (Desktop, HMD, Left hand, Right hand, —
  each a collapsed Expander), and Settings (Voice, VRChat, API keys, Display — all start
  collapsed), switched by a WinUI Pivot at
  the top of the left column (the Windows Phone metro pivot; each PivotItem
  holds its view's ScrollViewer, so no code reacts to the switch). Control holds Start/Stop
  on the left and the UI-language button right-aligned; the Send text box
  lives at the top of the feed (right column), not in Main, so it is
  always visible next to the log. Languages holds the From dropdown, the To dropdown, and
  the target-language quick buttons under it. Main also holds the Advanced
  options as plain ToggleSwitch rows — show transcription, translate
  my/incoming speech — moved out of the Settings Voice section so they
  aren't buried (no expander: the section is small). There is no
  transcription-only toggle: "Transcription only" is a target language
  instead, first in the To dropdown and last among the quick buttons;
  picking it sets `SpeechToTextOnly`, and the real target language is
  kept so the recognizers always have a language. The Overlay pivot holds one section per overlay, each with its own
  render/display settings — there are no shared settings. Desktop: enable
  toggle, max entries, font size, display sec, show original
  transcription. HMD / Left hand / Right hand: enable toggle, position
  X/Y/Z, plus max entries, font size, width, opacity, display sec,
  fadeout sec, show original transcription. The desktop anchor ignores
  width/opacity/fadeout (its window is screen-sized and hides without
  fading), so it shows no rows for them. Each target renders its own
  frame from its own settings (font / max entries / show original), so
  two anchors can show different sizes of the same feed. Every
  toggle sits on the right of its label (label wraps if the row is too
  narrow). The three Main toggles (show transcription, translate my
  speech, translate incoming speech) share one Grid, left-aligned, with
  a `*` label column and an `Auto` toggle column, so the toggle column
  is sized to the longest label instead of stretching across the whole
  pane — before, each row was its own stretched Grid and the toggle sat
  at the far right with a huge gap, so the labels wrapped while there
  was still space for the divider to close. The `*` column does NOT
  stretch the Grid: measured with a Uno Skia harness (Wine cannot run
  WinAppSDK — it needs Microsoft.WindowsAppRuntime.dll), the Grid is
  341 wide at pane widths 600 and 400, and only shrinks (labels
  wrapping, toggle moving left) once the pane narrows below the content
  width. A both-`Auto` attempt (049d5a6) was reverted: it never shrinks,
  so at a 200-wide pane the Grid stays 341 and the toggle is clipped
  off the pane edge instead of the labels wrapping. The real cause of
  the early pushing (user, Dec 4, was on 85a561e): a ToggleSwitch is
  154px wide by default — the 40px switch plus the On/Off text plus a
  MinWidth that pads the rest — so the Grid was 341 and the divider
  started pushing the toggles while still ~100px from the visible
  switch. Fix (18e0b8c+): the three Main toggles set OnContent="",
  OffContent="" and MinWidth="0", so each ToggleSwitch is just the
  52px switch (no On/Off text); measured Grid 239 wide, and the labels
  only start wrapping once the pane narrows below 239, i.e. when the
  divider is actually at the toggle. The same three attributes were
  later applied to all nine Overlay toggles (Desktop / HMD / Left /
  Right sections) at the user's request, so every ToggleSwitch in the
  app is now just the 52px switch. Pivot content: the three views'
  root StackPanels had Padding="8", insetting the content 8px on each
  side of the Pivot; removed at the user's request (Dec 4) so the
  content spans the full Pivot width. The VRChat checkboxes stay checkboxes in Settings. API keys are
  plain text boxes, not password fields, so keys can be seen and pasted.
  Display holds the log font size and the max log entries
  (`log_max_entries`, 10–1000). Start/Stop and Restart to
  update use the system accent button style so the two actions users must
  notice stand out. Voice holds speech: From/
  recognizer/translator/mic (the To dropdown lives only in Languages,
  not duplicated here). The quick
  buttons switch the target language in one tap — Korean, Japanese,
  Chinese, Arabic, Spanish, then Transcription only, in that order —
  through the same path as the To dropdown. They are ToggleButtons: the
  active one is checked, which renders it in the accent color, pressed
  in. A dropdown never changes on
  mouse-wheel scroll unless its list is open, so scrolling the pane can't
  flip a setting the cursor passes over. UI language: `UiLanguage.cs`
  translates the whole UI into English, Korean, Japanese, Chinese, Arabic,
  Spanish and Russian (one table, no .resx); it defaults to the Windows
  display language and is switched from a button on Main showing the current
  language's flag + native name, with a menu listing all seven the same
  way. The flags are real pictures, not emoji — Windows has no flag glyphs
  (Segoe UI Emoji renders them as the two-letter code) — bundled as loose
  PNGs in `Assets/flags/` (loaded via `ms-appx` URIs, cached by
  `FlagImages.cs`), flat 4:3 renders of lipis/flag-icons via flagcdn.com, MIT (license
  in `Assets/flags/LICENSE.txt`); Arabic uses the Saudi flag as the
  conventional stand-in. Saved as `ui_language`, empty means follow Windows. The From dropdown is on Main too, synced with
  the one in Voice, and on a true first run it defaults to the UI
  language (Spanish maps to es-ES, the Source list has no plain "es").
  Layout stays left-to-right in all languages; changing the UI language
  restarts the engine like any other setting change. The Send text box sends typed text
  directly: no Start needed (standalone in `AppEngine` when the
  mic pipeline isn't running), and typing in it shows the VRChat typing
  indicator, cleared 5s after the last keystroke or on send. When
  "Translate my speech" is off the typed text goes out verbatim — no
  translation, no "(original)" suffix (`Chatbox.SendVerbatim`); when it
  is on, the text is translated as before. The indicator
  is keystrokes-only — speech output never sends it — and only character
  keys trigger it (Backspace, Delete, arrows, Enter never do). True goes
  out only once, when typing starts (false-to-true transition), not on
  every keystroke: one True per keystroke is a burst of ~50 packets for
  a long message, and VRChat's OSC rate limit can drop the False that
  follows it, leaving the indicator stuck. The clear
  runs on a thread-pool timer, not a `DispatcherTimer`: the old 5s idle
  clear and 1s post-send re-clear both ran on `DispatcherTimer`s and the
  typed indicator still took ~15s to clear while the speech one (cleared
  directly from the recognizer thread) cleared promptly, so the clear no
  longer depends on the UI dispatcher — and it repeats, false going out
  every 500ms for 6s after a clear, so one lost false or a VRChat re-show
  when the message lands can't hold the indicator. Typing again ends the
  repeat window. Speech typing is driven separately by
  the mic pipeline: true on interim, false the moment the mic final
  arrives — before translation, so a slow translator can't hold the
  indicator — and on a 3s interim-idle timeout if the final is late (a
  noisy room can keep Bing's turn alive long after the user stopped
  speaking); incoming speech and typed sends never drive it. A "Debug
  typing logs" toggle (VRChat settings, off by default — the lines are
  spammy, several per second while typing or speaking) logs every typing
  send with its writer (`manual` vs `mic`, `Chatbox.SetTyping`) plus
  reason lines at each state transition, in the usual `logs/` — for
  tracing a stuck indicator. The two writers share one bool in VRChat
  with no coordination: a mic interim re-asserting true after the manual
  clear is the prime suspect when the indicator clears on a short test
  but sticks on a longer one. The
  recognizer's connect/disconnect state shows in the status text
  ("Mic connecting…", "Mic disconnected", same for Desktop), deduped
  per pipeline so the every-turn Running event doesn't spam it; a Bing
  reconnect also reports its attempt and next delay there. The title bar shows the short build
  SHA from `version.txt`, so a stale build is visible at a glance.
- `Languages.cs` — generated from upstream
  `KikitanTranslator.Photino/UserInterface/src/util/constants.ts`, plus
  the fork's "Transcription only" target first in the list
  (`ConfigObject.TranscriptionOnlyTarget`).
- `OscWatcher.cs` — copied from upstream Photino (mute detection), namespace
  adjusted.

**`KikitanTranslator.Base`** — one additive edit, marked `// FORK`:

- `Utility/AppConfig.cs`: overlay/feed settings — per anchor
  (`overlay_max_entries/font_size/opacity/width_cm/show_original/display_duration_sec/fadeout_duration_sec`
  each suffixed `_desktop` / `_hmd` / `_left` / `_right`),
  `overlay_hmd_enabled` / `overlay_left_enabled` / `overlay_right_enabled`,
  `overlay_pos_x/y/z_hmd/left/right`,
  `desktop_overlay_enabled`) plus Uno-only UI settings
  (`ui_scale`: window/control scale percent, applied live with no restart;
  `log_font_size`; `log_max_entries`: how many entries the app log keeps,
  10–1000, default 200). `TranscriptionOnlyTarget` ("transcription") is the
  code for the transcription-only target. Unknown to upstream builds, which ignore extra
  JSON members. One-time migrations on load: a config with the old single
  `overlay_anchor` + `overlay_pos_x/y/z` (and no per-anchor keys) enables
  that anchor and copies its position to all three anchors, so nothing
  moves; and a config with the old shared render/display settings
  (`overlay_max_entries`, `overlay_font_size`, `overlay_opacity`,
  `overlay_width_cm`, `overlay_display_duration_sec`,
  `overlay_fadeout_duration_sec`, `overlay_show_original`) copies them to
  all four anchors, so nothing changes visually. The old keys are dropped
  on the next save. `feed_show_own` is
  gone — own mic is always in the feed.
- `Recognizers/Bing.cs`: the library's auto-reconnect is disabled
  (it retries immediately, which fed a Nov 30 reconnect storm: 19
  connection setups in 5s, each `Start()` building a new client without
  disposing the old one, memory climbing until the process died). The
  disconnect handler is now the only restart path: one restart at a
  time (single-flight + stale-client guard), the old client disposed,
  exponential backoff 2s → 4s → 8s → 16s → 30s, attempt counter reset
  on a successful connect, and the attempt + delay reported in the
  status text. A deliberate stop never restarts.
- `Kikitan.cs`: the mic mute gate ("disable when muted") is decided by
  the utterance, not by the moment the final arrives. Any interim that
  arrives while the gate is closed marks the utterance muted
  (`_utteranceMuted`), and its final is dropped even if it arrives after
  the user unmutes — otherwise audio captured while muted (e.g. someone
  else's voice echoing into the mic) leaked out on unmute, because the
  gate check at final time saw the gate open. Only an interim passing
  the gate (a clean utterance starting after the reopen) clears the
  flag, never a final: Groq sends an empty final at speech-end before
  the real transcript final, and that empty final must not clear it.
  Each mic recognizer now receives silence while muted and
  "disable when muted" is on. The recognizer can finalize the existing
  utterance itself; the gate remains as a backstop for results belonging
  to muted-period audio. Typed text bypasses the gate (explicit user
  action, works while muted). This applies to the mic pipeline only.
  Credit: the silence-to-finalize approach and manual typing-clear
  ordering are adapted from Yakutan.

**`KikitanTranslator.Overlay`** — additive + small marked edits:

- `FeedPipe.cs` (new) — JSON DTOs + tolerant `FeedPipeReader`
  (returns null when the pipe is absent). The config carries one
  `FeedPipeAnchorConfig` per overlay (`desktop` / `hmd` / `left` /
  `right`: font size, max entries, width, opacity, display sec, fadeout
  sec, show original); positions and enable flags stay flat.
- `FeedRenderer.cs` (new) — multi-line feed renderer, extracted
  from `OverlayServer` so it can be tested in isolation (`tests/FeedTests`).
  DirectWrite text layout + Direct2D drawing into a WIC bitmap via Vortice
  (2026-12-14, replacing SkiaSharp + HarfBuzz; DirectWrite does shaping,
  bidi, and font fallback natively). Frames are plain straight-RGBA pixel
  buffers (`FeedFrame`); PNG encode is hand-rolled for the VR file fallback
  and test outputs. The legacy upstream `kikitan-pipe` single-message path
  (`OverlayReader`, `OverlayServer.SendText`/`DrawTextOnCanvas`,
  `OpenVROverlay.AddToQueue`, `Form1.SetImage`) was deleted in the same
  change — the Uno host never creates that pipe.
  Font size / max entries / show-original come from the anchor being
  rendered; **the box grows with content** (up to a cap,
  oldest lines trimmed) instead of shrinking text. Desktop entries render
  light-blue, mic entries white; overlay messages carry no timestamp
  (the log feed still shows them). An empty feed renders fully transparent —
  no "Waiting for speech…" placeholder.
- `OverlayServer.cs` — `StartFeedReader` poll loop; `SendFeed` renders one
  frame per enabled target from that target's own settings and routes it
  to the desktop form / VR overlays. One `OpenVROverlay`
  instance per enabled anchor (created lazily, hidden — never destroyed —
  when its anchor is turned off); each anchor's frame is its own render.
- `OpenVROverlay.cs` — one instance per anchor (HMD / left hand / right
  hand, each with its own overlay key), anchor presets with HMD
  fallback when a controller isn't tracked, per-anchor position offsets,
  display duration + fadeout, persistent feed display, per-tick transform
  updates for hand tracking, width/opacity from its own anchor config
  (passed per frame with its position). Legacy timed
  single-message path preserved.
- `Form1.cs` — `SetFeedImage` (persistent, optional display duration) /
  `ClearImage`; feed drawn larger than legacy messages.
- `Program.cs` — watchdog also accepts the Uno host process
  (`KikuVRCTan.exe`); VR overlay
  loop moved to a background thread so the desktop form runs alongside it.
- `Form1.cs` — desktop overlay is a borderless layered window now
  (no title bar): the frame is pushed with `UpdateLayeredWindow`
  per-pixel alpha, so the background is genuinely see-through (a
  translucent dark box, alpha 120 — the text stays opaque and readable)
  instead of the old lime TransparencyKey, which only keyed out one
  exact color and made the renderer's semi-transparent background come
  out opaque. The frame is drawn at a fixed scale (half the screen per
  2000px of canvas, content-width after the shrink) and the window fits
  the frame, bottom edge staying put so the feed grows upward as
  entries arrive. It moves by dragging the frame itself, and has small
  minimize/close buttons drawn into the frame's top-right corner
  (minimize to the taskbar; close just hides it). TopMost is
  re-asserted on show and on activation, so the overlay stays in
  front. Closing just hides it (the VR overlay lives in the same process, so the
  process must stay up); the setting stays on in the host and feed frames
  will not pop it back open until the desktop overlay is toggled off and
  on again. The window starts hidden and appears on the first feed frame,
  so no empty window sits on the desktop when the overlay is off.
  (Was a normal Sizable window with a title bar; before that, borderless
  fullscreen click-through, where nothing could move, minimize, or close
  it. Deliberately no overlay-to-host channel: close does not
  touch the setting.) The frame padding is 32 canvas px (was 70).

`Base/Recognizers/SenseVoiceRecognizer.cs` + `Base/Addons/AddonPack.cs`
— local SenseVoice Small recognizer (sherpa-onnx int8 ONNX on CPU, no
API key, no quota) as an opt-in addon pack: the base install stays
online-only and minimal, and SenseVoice does not appear in the
recognizer dropdown until the pack is installed from Settings → Local
addons (Download/Remove UI with progress; nothing downloads without a
click). The pack (`addons/sensevoice/` beside the exe, survives
updater manifest cleanup) holds the sherpa-onnx native library and the
~239 MB model, downloaded per-file from NuGet/Hugging Face with
SHA-256 verification; the managed sherpa-onnx assembly and
onnxruntime 1.28 stay in the base install (Silero VAD needs
onnxruntime anyway, and the pack native binds against it). Five
languages only (zh/yue/en/ja/ko); an unsupported language still runs
with auto-detect, with an inline note under the recognizer dropdown
shown only while that dropdown is focused. VAD-segmented like the
Groq recognizer, with pseudo-interims: the growing buffer re-decoded
every 500 ms. Emits interims, so the Cloudflare interim translator
lane applies to it as well as Bing.

`sln` — Uno project added (WinForms project deleted). The Uno build also builds + stages
`KikuVRCTan.Overlay.exe` in an `overlay/` subfolder next to the host exe — not
in the same folder. Originally SkiaSharp native isolation: the Skia host shipped a
loose `libSkiaSharp.dll` (4.156.0) while the overlay used SkiaSharp 3.119.2;
sharing the folder made the overlay load the host's native 156.0, fail
SkiaSharp's native-version check, and die silently at startup (2026-11-26).
Skia is gone from both sides; the subfolder stays so the overlay's files never
collide with anything the host ships.

## Upstream sync strategy

- Every fork change is marked `// FORK (feed-overlay):` — grep for it.
- Rule: **additive only** in shared projects (`Base`, `Overlay`). New files or
  new blocks; no signature changes, no restructures. The only modified shared
  file with logic is `OverlayServer.cs`/`OpenVROverlay.cs`/`Form1.cs`
  (overlay), each change fenced by `// FORK` comments.
- To pull upstream: `git fetch upstream && git merge upstream/main`
  (resolve; the `// FORK` blocks are small and localized). The Photino web UI
  is untouched, so its churn never conflicts with the Uno host.

## Distribution

No installer — KikuVRCTan is portable. The workflow publishes a
self-contained, single-file win-x64 build (`PublishSingleFile`; the zip holds
the two exes, `silero_vad.onnx`, the `Assets/flags/` pictures, and `version.txt`) as
`KikuVRCTan-portable.zip`, attached to the `feed-overlay-latest` prerelease
(and as a workflow artifact).

Download, extract anywhere, run `KikuVRCTan.exe`. Everything
(app, `config.json`, `logs/`) stays in that one folder: no %APPDATA%, no
registry, no install step, no admin rights. To update, extract the new zip
over the same folder — the zip contains no `config.json`, so your settings
survive.

A simple self-updater (`Updater.cs`) checks `version.txt` on the release at
startup; on mismatch it downloads the zip in the background and shows a
"Restart to update" button, which applies the update via a batch script
(preserving `config.json`) and restarts the app. A "Check for updates"
button at the top of Settings runs the same check on demand — the startup
check stays silent when up to date, but a button press wants an answer, so
it reports "You're up to date" or "Update check failed" in the status text.
The button stays in Settings, but the status text lives on Main, so clicking
it switches the visible Pivot to Main first — the result (and the check's
progress, "Downloading update...") shows live where the status is. An update
found shows the "Restart to update" button and "Update downloaded"
as before. One check at a time: a manual click during the startup check (or
a double click) joins the in-flight one instead of downloading the same zip
twice to the same temp path — the check-and-set is under a lock, since the
startup check runs on a thread-pool thread and a button click on the UI
thread, so without it both could pass the in-flight test and start two
downloads. And once an update is downloaded and waiting for restart, a
later check returns UpdateReady straight away without downloading again
(the local version.txt still reads old until the restart, so without this
every later check would re-download the same zip). Later checks still
re-read the remote version.txt: a newer release replaces the pending
download, the same version keeps it, and a remote matching the local
version clears the stale pending download. The zip also ships a
`manifest.txt` listing every shipped file; on update the app deletes files
the old manifest lists but the new one doesn't, so files a release stops
shipping don't linger. Only ever-listed shipped files are deleted — user
files in the folder are never touched.

Selecting an engine whose API key is not configured (Groq/Gemini
recognizer, Groq final translator, Cloudflare interim translator) shows
a warning under that dropdown — "… API key is not configured in
settings." — with an "Open API key settings" link that expands the API
keys section and focuses the missing field. Each API key field has a
link-out icon beside it (Groq console, Google AI Studio): click opens
the page, right-click offers open/copy, and the tooltip shows the URL.
Cloudflare: the account ID icon opens the Workers AI REST API
quick-start page (shows the account ID; the endpoint is
account-scoped, so the token alone is not sufficient), and the token
icon opens a template URL prefilled with name "KikuVRCTan" and only
the Workers AI Read permission — the one permission `/ai/run` needs
(template key `ai`, verified live; the quick-start page's own token
button also adds Edit). For future user docs: state that only
Workers AI Read is required.

Bergamot (Firefox Translations) is a local translator option for both
the final translator (index 2) and the interim translator (index 2),
shown in those dropdowns only while its engine addon is downloaded
(like SenseVoice in the recognizer dropdown; download it from
Settings > Addons > Translators),
via Tarjamot, a pure-.NET reimplementation of the Bergamot engine
(net10-only, so `BergamotTranslator.cs` lives in the Uno host). The
engine dlls are an addon pack too: excluded from the base zip
(ExcludeAssets=runtime) and downloaded from the addons section, where a
resolving handler loads them from the pack folder — no reflection. The
pack id embeds the Tarjamot version, so an app update expecting a
newer engine re-downloads instead of loading stale dlls. Models are per language
pair (17-55 MB int8, non-English pairs pivot through English) and
download on first use into `addons/bergamot/models` — only pairs the
configured languages need, both directions prewarmed at engine start.
Translations return no result until the download finishes; the status
line reports downloading/ready/failed. The Addons category in Settings, above the buttons (Recognizers/Translators sub-categories) lists
installed pairs and offers Remove. "Download pairs automatically"
(default on) can be turned off per the addon: then pairs download only
from the "Download current pair" button there, and selecting Bergamot
with the configured pair missing warns under the dropdown with a link
to the addons section. Languages with no Bergamot pair
(hy, kk, km, lo, mk, mn, ne, or, pa, si, uz) warn under the dropdown.

"Send Text Automatically" (Settings > VRChat, default on; upstream's
"Send without waiting for finish") sends interim speech and the Send
box text to the VRChat chatbox live as spoken/typed — throttled to
2 updates/s for typing, latest text only, no notification SFX on
interims, typed text truncated to 144 chars. Whether OSC sends count
against VRChat's manual rate limiter (2026.2.1: 5 manual messages per
5s) is undocumented; the "auto sent" exemption appears to cover the
client's own Send Text Automatically updates. The final send replaces
the preview. Finals go through upstream's queue with its per-character
display hold restored 2026-12-22 (`chatbox_wait_per_char_ms`, default
30, no UI field): each final stays up translation-length × ms before
the next queued final replaces it, pending a different approach to
issue #14.

## Tests

`tests/FeedTests` — Linux-runnable: feed pipe round-trip (skipped on Linux,
named MMFs are Windows-only) and `FeedRenderer` scenarios saved as PNGs for
visual inspection. The Uno UI and OpenVR overlay need real Windows.
