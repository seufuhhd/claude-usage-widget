# Claude Usage Widget

A small widget that shows your 5-hour and weekly Claude limits on the Windows taskbar while Claude Desktop or Claude Code is running.

![The widget on the taskbar, next to the clock](taskbar.png)

> Unofficial. This project is not made, endorsed or supported by Anthropic. "Claude" is a trademark of Anthropic.

Hover over it for the details:

![The usage panel open above the widget](hover.png)

Click it for the menu, with your usage history and all the options:

![The usage panel and menus](screenshot.png)

## Install

1. Download `ClaudeUsageWidgetSetup.exe` and run it.
   Windows may warn about an unknown publisher, because the file is not signed: choose **More info**, then **Run anyway**.
2. Open Claude Desktop, or start a new Claude Code session in any terminal. The widget appears on the taskbar.
3. If Claude Code is signed in in your terminal, you are done. Otherwise click the widget, choose **Keep updated during chats** and sign in with your Claude account. Without this, the numbers only refresh while you use Claude Code.

It installs for the current user only and needs no administrator rights.

**You need** Windows 11 or Windows 10 (version 1809 or later), [Claude Desktop](https://claude.ai/download) or [Claude Code](https://code.claude.com/docs/en/setup), and a Claude plan with usage limits. If the sign-in says it cannot find Claude Code, open the Code tab in Claude Desktop once and try again.

Claude Code running inside WSL is not supported, because the widget cannot see those sessions.

### Windows 10

The same installer works for both; the widget adapts to the taskbar it finds. Windows 10 support is new and has so far only been tested on 1 Windows 10 taskbar, so please open an issue if something looks off. The menus start in the solid style there, and have square corners.

## What it does

- Shows how much of each limit is used, or left, and when it resets. Hover for details.
- Turns into a countdown when a limit is used up, and can notify you when it resets.
- Keeps a graph of the last 24 hours or 7 days.
- Sits in any free spot on the taskbar, on any edge of the screen, and moves aside as apps open. Move it with the arrows in its menu, the arrow keys or the scroll wheel.
- Has a frosted or solid menu in a colour you choose.

## Privacy

- Your settings, usage history and sign-in stay on your PC, in `%USERPROFILE%\.claude\usage-taskbar`. Do not share that folder: `claude-code` inside it holds your sign-in.
- The widget makes no network requests itself and sends nothing to the author. It asks the Claude Code on your PC for your limits, and that program talks to Anthropic. No prompt is sent, so checking does not use up your limits.
- If Claude Code is already signed in in your terminal, the widget lets it use that sign-in. It never opens or changes it, and **Keep updated during chats** switches this off.
- While a Claude Code session is open, a small add-on tells the widget that it is there and passes its numbers on.

The way Claude Code reports limits is marked experimental by Anthropic, so an update to Claude may break the widget until it is adapted.

## Uninstall

Windows Settings > Apps > Installed apps > **Claude Usage Widget** > Uninstall. You can choose whether to delete your settings, history and sign-in as well.

## Without a window

| Command | What it does |
|---|---|
| `ClaudeUsageWidgetSetup.exe /install` | Installs or updates. Add `/nostartup` to leave out starting with Windows. |
| `ClaudeUsageWidgetSetup.exe /uninstall` | Uninstalls. Add `/deletedata` to delete settings, history and sign-in too. |

## Build it yourself

Everything is in `source`. It builds with the C# compiler that comes with Windows:

```powershell
powershell -ExecutionPolicy Bypass -File source\build.ps1
```

- `source\widget` – the widget
- `source\addon` – the Claude add-on
- `source\installer` – the installer
