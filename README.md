# <img src="Assets/Logo.png" width="40" align="center" alt=""> AI Usage Tracker

A Windows desktop app that shows **how many tokens each AI model used** on your computer, and an **estimated cost** at API prices.

It doesn't sign in to any account and sends no data over the internet. It only **reads** the log files that your AI tools already write to disk.

<!-- To add a screenshot: add docs/screenshot.png and remove the comment markers around the line below.
![Screenshot](docs/screenshot.png)
-->

## Features

- Summary cards: estimated cost, total tokens, input, output, cache reads and writes, request count
- Table by tool and model; click a column header to sort (the order is kept when the data refreshes)
- Daily usage chart, in tokens or dollars; hover a bar to see the breakdown by model
- Filters for time period (today, 7 / 30 / 90 days, all time) and tool
- Refreshes by itself every minute; press **F5** or click **Refresh** to refresh now. Only new log lines are read, so a refresh takes milliseconds
- Editable price list (`prices.json`)
- Command-line summary export (`--dump`)
- English and Turkish interface

## Language

The app opens in Turkish on Turkish Windows and in English everywhere else. Use the language menu in the top-right corner to switch at any time; your choice is saved in `%APPDATA%\AIUsageNet\settings.json`.

Numbers and dates follow the selected language (for example `1,234,567` and `Nov 6` in English, `1.234.567` and `06.11` in Turkish).

To add a language, add a value to the `Lang` enum and a translation for each entry in the string table in `Localization.cs`.

## Supported tools

| Tool | Where it reads from | Status |
|---|---|---|
| Claude Code | `%USERPROFILE%\.claude\projects\**\*.jsonl` | Tested |
| Google Antigravity | `%USERPROFILE%\.gemini\antigravity\conversations\*.db` | Tested ¹ |
| OpenAI Codex CLI | `%USERPROFILE%\.codex\sessions\**\*.jsonl` (or `CODEX_HOME`) | Experimental |
| Gemini CLI | `%USERPROFILE%\.gemini\tmp\*\chats\*.json` | Experimental |

¹ Antigravity's log format isn't documented; the app reads it through reverse engineering. An Antigravity update may break this.

**Not supported:** web and desktop chat apps such as gemini.google.com, the Gemini desktop app, ChatGPT and claude.ai don't save token counts to your computer, so this app can't see them.

## Installation

1. Download the latest `AIUsageNet-vX.Y.Z-win-x64.zip` from the [Releases](../../releases) page.
2. Extract it to a folder and run `AIUsageNet.exe`.

You don't need to install .NET; everything is included in the exe. Requires 64-bit Windows 10 or 11.

> The exe isn't code-signed, so Windows SmartScreen may show a warning the first time you run it. Click **More info → Run anyway** to open it.

## How the cost is calculated

The amount shown is an **estimate of what the same usage would cost at API prices**. If you use these tools through a subscription (such as Claude Pro/Max), this isn't what you actually pay.

- Prices are in USD per 1 million tokens and are stored in `%APPDATA%\AIUsageNet\prices.json`. The app's **Prices** button opens this file.
- A price applies when the model name starts with one of the file's keys. If several keys match, the longest one wins.
- If `cache_read` is missing, it defaults to 10% of the input price.
- If `cache_write` is missing, Anthropic's rule applies: 1.25× the input price for 5-minute cache writes, 2× for 1-hour cache writes.
- Models with no price show "—" as their cost, and a "+" is added next to the total. Hover the total to see which models have no price.
- If `prices.json` isn't valid JSON, the app uses the default prices and shows the error in the status line.

To add a model:

```json
"gpt-5": { "input": 1.25, "output": 10.0, "cache_read": 0.125 }
```

The default prices come from Anthropic's and Google's official pricing pages as of November 2026. You'll need to update the file when prices change.

## Command line

```bash
AIUsageNet.exe --dump report.txt
```

Writes a per-model summary to `report.txt` as tab-separated text, then exits without opening a window. The output uses your saved language; add `--lang en` or `--lang tr` to choose one for this run only.

## Building from source

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```bash
git clone <repository-url>
cd AIUsageNet
dotnet run
```

To build a single-file exe:

```bash
dotnet publish -c Release -r win-x64 -o publish
```

### Releases

Pushing a version tag makes GitHub Actions build the exe and attach it to a new GitHub Release:

```bash
git tag v0.1.0-beta
git push origin v0.1.0-beta
```

#### Version numbering

The app is in beta. Versions follow [Semantic Versioning](https://semver.org/), so update checkers order them correctly:

| Tag | Meaning |
| --- | --- |
| `v0.1.0-beta` | First beta |
| `v0.1.0-beta.2`, `v0.1.0-beta.3`, … | Later betas of the same version |
| `v0.1.0` | Stable release, once the beta is done |

They sort as `0.1.0-beta < 0.1.0-beta.2 < 0.1.0-beta.10 < 0.1.0`. Always use the dot before the beta number (`beta.2`, not `beta2`): without it, `beta10` would sort before `beta2`.

Tags with a suffix (anything after `-`) are published as GitHub pre-releases; tags without one become normal releases.

The release build takes its version from the tag. Before tagging, also set `<Version>` in `AIUsageNet.csproj` to the same number (without the `v`) so local builds show it too.

### Adding support for a new tool

1. Write a loader that returns a list of `UsageRecord` objects. See `LoadClaudeCode` in `UsageData.cs` or `AntigravityLoader.cs` for examples.
2. Add it to the list in `UsageLoader.LoadAll`.

Pull requests are welcome.

## Privacy

- The app makes no network connections.
- It only reads log files and never changes them. Antigravity databases may be locked while Antigravity is running, so the app reads from a temporary copy and deletes the copy right after.
- It doesn't store any conversation content. It only uses token counts, model names and dates.

## License

[MIT](LICENSE)

## Disclaimer

This project isn't affiliated with Anthropic, Google or OpenAI. Product names are trademarks of their respective owners. Costs shown are estimates; check your provider's console for your actual bill.
