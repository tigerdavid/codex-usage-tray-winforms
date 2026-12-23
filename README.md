# Codex Usage Tray for Windows

A lightweight Windows tray app for monitoring Codex / ChatGPT Codex usage from the local Codex CLI login session.

This is a small WinForms app, intended as a portable alternative to an Electron tray app.

## Tray menu (v0.5.9)

Right-click for refresh, floating window visibility, settings, updates and exit. Use **设置 → 常规** for preferences, **账号与监测** for sign-in and monitoring, and **额度详情** for remaining quotas and reset times. Monitoring switches apply immediately.

## Gemini Web (Windows x64)

**设置 → 账号与监测 → Gemini Web → 开启监测**. With Google Chrome installed, sign in once in the separate Chrome window and close that window after [Usage limits](https://gemini.google.com/usage) loads. The tray uses the configured proxy and a dedicated local Chrome profile (`%LOCALAPPDATA%\CodexUsageTrayWinForms\WebChrome057`). It does not copy your regular browser profile or require an extension. **Gemini Web → 关闭监测** stops further checks but retains this local sign-in. Use **Gemini Web → 重新登录** to sign out or switch accounts.

Every five minutes after a check, a headless Chrome process loads the usage page and exits. The tray parses the rendered page in memory. **Gem Web** shows remaining 5h and weekly percentages, not AI credits. Reset times use the page's timezone. This depends on the website layout and language; if reading fails the row shows a status instead of cached percentages. It is independent of Antigravity.

## Antigravity Gemini and Claude/GPT monitoring (Windows x64)

**设置 → 账号与监测 → Antigravity → 开启监测**. If prompted, sign in to Google in your browser. The tray checks for a compatible Google-signed Antigravity CLI (`agy` 1.5.22+) and reuses its existing session. If missing, it automatically downloads [Google’s x64 release](https://github.com/google-antigravity/antigravity-cli/releases/tag/1.6.1) (~110 MB), verifies pinned SHA-256 hashes of both ZIP and EXE, and installs under `%LOCALAPPDATA%\CodexUsageTrayWinForms\components`. Allow ~450 MB free space. No administrator rights or PATH changes required. The configured proxy applies to downloads and CLI calls.

The official CLI manages its own credentials. The tray reads `agy usage --json` on setup, manual refresh and scheduled checks (at most once every five minutes for timer checks). Choose **Antigravity → 关闭监测** to stop checks. No Cloud project, OAuth JSON or relay needed. Personal subscription isolation is retained on upgrade. When a user gateway is detected during setup, the tray asks before enabling personal login. Existing v0.4 credentials remain untouched and are not used. Review any previous grants in your Google account before revoking shared access.

## Features

- Windows system tray indicator for Codex usage
- Compact always-on-top card: one row per service, aligned 5h and 7d remaining percentages. Hover for reset times (UTC+8).
- Shows 5-hour and weekly remaining quota percentages
- Shows the nearest reset countdown
- Configurable refresh interval
- Configurable proxy, defaulting to `http://127.0.0.1:7897` for Clash Verge-style local proxy setups
- Keeps the last successful usage display when a temporary proxy/SSL/network error happens
- Low-quota desktop notifications
- Optional Windows startup entry
- Built-in Codex CLI login helper
  - runs `codex login` when Codex CLI exists
  - installs/updates `@openai/codex` via npm when needed
  - can install Node.js LTS via winget when npm is missing
- Manual GitHub Release updater
  - use the tray menu item `检查更新`
  - verifies the release asset SHA-256 digest when GitHub provides one
  - replaces the executable only after the app exits and keeps the previous EXE as a rollback backup

## Download / Run

Download the release zip, extract it, and run:

```text
CodexUsageTray.exe
```

This lightweight build is framework-dependent and requires:

- Windows 10/11
- Microsoft .NET Desktop Runtime 8.0 or newer

If the app does not start, install the .NET 8 Desktop Runtime:

https://dotnet.microsoft.com/download/dotnet/8.0

## Codex login

The app reads the Codex CLI ChatGPT login file from:

```text
%USERPROFILE%\.codex\auth.json
```

If it is missing, use the tray menu:

```text
Open Codex Login / 打开 Codex 登录
```

The helper will try, in order:

1. `codex login`
2. `npm install -g @openai/codex`, then `codex login`
3. `winget install OpenJS.NodeJS.LTS`, then npm install, then `codex login`

## Proxy

The default proxy is:

```text
http://127.0.0.1:7897
```

Change it in the settings window if your Clash / proxy port is different. Leave it empty to connect directly.

## Important note

This app uses the same local OAuth login file created by Codex CLI and calls an internal ChatGPT/Codex usage endpoint:

```text
https://chatgpt.com/backend-api/wham/usage
```

This is not a stable public OpenAI API. It may change or stop working at any time. Do not publish or share your `%USERPROFILE%\.codex\auth.json` file.

## Build from source

```bash
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish-fd
```

The output `publish-fd/CodexUsageTray.exe` is the lightweight framework-dependent executable.

## License

MIT
