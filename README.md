# Codex Usage Tray for Windows

A lightweight Windows tray app for monitoring Codex / ChatGPT Codex usage from the local Codex CLI login session.

This is a small WinForms app, intended as a portable alternative to an Electron tray app.

## Experimental Gemini monitoring (v0.4.0)

Right-click the tray icon → Gemini OAuth 登录. Select your own Google Cloud **Desktop app** OAuth client JSON locally, then review the browser consent request. This requests the broad `cloud-platform` scope, not a quota-only permission. Never upload the JSON or tokens. The client configuration and refresh token are protected by Windows DPAPI for the current user. Sign in separately on each PC.

No Gemini CLI or remote relay is needed. The Google quota endpoint is internal; live third-party authorization and quota accuracy are not yet verified. To use only Codex, select 关闭 Gemini 监测. This stops polling without revoking access.

## Features

- Windows system tray indicator for Codex usage
- Floating always-on-top usage card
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
  - use the tray menu item `检查 GitHub 更新`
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
