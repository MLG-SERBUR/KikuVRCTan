# KikuVRCTan

Translates what you say into the VRChat chatbox, and translates what other people say back to you in the app and in overlays. Windows only.

<!-- TODO: screenshot of the main window -->

## Download

1. Download [KikuVRCTan-portable.zip](https://github.com/MLG-SERBUR/KikuVRCTan/releases/download/latest/KikuVRCTan-portable.zip).
2. Extract it anywhere.
3. Run `KikuVRCTan.exe`.

There's no installer. Your settings (`config.json`) and logs are kept in the same folder as the exe. The app updates itself. If you update by hand instead, just extract the new zip over the old folder. Your settings won't be overwritten.

## Features

- **Your speech to chatbox** — what you say gets recognized, translated, and sent to the VRChat chatbox over OSC, with what you actually said included. It can send as you talk instead of waiting for you to finish, and the typing indicator shows while you speak or type.
- **Incoming speech** — audio from VRChat (or another app, or a render device) gets recognized and translated for you. Mic and incoming are separate, each can be turned on or off, and muting yourself in VRChat can turn the mic side off.
- **Live feed** — both sides in one scrolling log, with timestamps and the original text under each translation. Speech that's still in progress shows dimmed until it's done. The feed isn't saved anywhere.
- **Desktop overlay** — a draggable caption window over your desktop with the latest lines. It can hide itself while SteamVR is running.
- **VR overlays** — the same feed in SteamVR, on your headset, left hand, or right hand. Each one has its own position, size, opacity, and display settings.
- **Transcription only** — pick "Transcription only" as the target language if you just want speech-to-text in the chatbox, no translation.
- **Typed messages** — type in the Send box and send it to the chatbox, translated or as-is. Works without pressing Start.
- **Languages** — 26 source languages (including 6 Spanish dialects) and more targets than that, with quick-switch buttons for the ones you use often. The UI itself is in English, Korean, Japanese, Chinese, Arabic, Spanish, and Russian.
- **Recognizers and translators** — Bing works out of the box. Groq and Gemini recognizers and a Groq translator work with your own API keys. There are also optional addons you can download from inside the app: SenseVoice for local recognition (no API key) and Bergamot (Firefox Translations) for local translation. Live translation of in-progress speech can use Cloudflare Workers AI (your own account) or Bergamot.
- **Dev builds** — Settings → Maintenance → "Enroll in dev builds" switches updates over to the `dev` prerelease. Dev builds are untested and might be broken. Unenroll to go back to the regular release.

## How to build

Windows only. You need the .NET 10 SDK and the .NET 9 SDK.

```powershell
git clone https://github.com/MLG-SERBUR/KikuVRCTan
cd KikuVRCTan
dotnet publish KikitanTranslator.Uno/KikitanTranslator.Uno.csproj -f net10.0-windows10.0.19041 -c Release -r win-x64 --self-contained true -o KikitanTranslator.Uno/publish/app
```

That puts the app in `KikitanTranslator.Uno/publish/app`. It's the same publish GitHub Actions runs for the portable zip.

## Credit

- **[Kikitan Translator](https://github.com/YusufOzmen01/kikitan-translator)** — the base this is forked from, kept for its speed and simplicity. Most of the speech and translation backend is upstream. This fork replaces the UI with a native Windows app (Uno Platform / WinUI 3) and adds the live feed, the desktop and VR overlays, and the portable zip.
- **[VRCT](https://github.com/misyaguziya/VRCT)** — VR overlay behavior: hand-anchor placement defaults, display duration with fade-out, and pulling the VRChat mute state at startup (its Mic Mute Sync).
- **[Yakutan](https://github.com/febilly/Yakutan)** — the local SenseVoice recognizer option, feeding the recognizer silence while you're muted so it finishes the sentence you were saying, and the order the typing indicator clears when you send a typed message.
- **Realtime Translator** — tight caption boxes on the desktop overlay.

## License

MIT. See [LICENSE.md](LICENSE.md).
