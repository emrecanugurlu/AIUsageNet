# <img src="Assets/Logo.png" width="40" align="center" alt=""> AI Usage Tracker

A Windows desktop app that shows **how many tokens each AI model used** on your computer, and an **estimated cost** at API prices.

**0.1.0-beta.5** runs locally without an account. Only the explicit update check and GitHub link contact GitHub. No usage records are sent. Screenshots use sample data.

![Overview](docs/overview.png)

![Analytics](docs/analytics.png)

## Features

- Summary cards: estimated cost, total tokens, input, output, cache reads and writes, request count
- Table by tool and model; click a column header to sort (the order is kept when the data refreshes)
- Usage chart in tokens or dollars. Histories longer than 180 days are grouped into date ranges. Hover a bar for its dates and model breakdown.
- Filters for time period (today, 7 / 30 / 90 days, all time) and tool
- Refreshes by itself every minute; press **F5** or click **Refresh** to refresh now. Live monitoring also schedules a refresh after file changes
- Editable price list (`prices.json`)
- Command-line summary export (`--dump`)
- English and Turkish interface

## Beta 5 dashboard

- **Analytics** shows hourly activity, a 53-week heatmap, model and project shares, comparisons, average priced request and estimated cache read savings. Choose **Custom dates** for an inclusive local range. Use + and − to zoom.
- **Projects** and **Sessions** group the filtered records. Folder names can coincide. Session spans include idle time. Select **All time** to include undated imports in totals. Charts require dated records.
- **Models** simulates another model at standard speed. **Pricing** sets exact-model rates by effective date. The latest applicable rate wins. Earlier or undated requests use the base list.
- **Subscriptions** compares monthly fees with this month's estimated API spend. **Budget** projects month-end usage from the daily average. Daily and monthly alerts use priced requests only, at 80% and 100%. Zero disables a limit. Alerts depend on Windows notification settings.
- **Reports** groups filtered data by day, Monday-based week or month and saves CSV, Excel, PDF or JSON in USD. Blank costs indicate missing rates.
- **Settings** controls light, dark and Windows themes, cards, compact rows, tray, startup, live monitoring and always-on-top. Enter EUR and TRY per USD manually. Hiding amounts masks the dashboard and disables report exports. Files remain unencrypted.
- **Mini** shows today's totals. Enable tray mode and minimize to run in the background. Double-click the tray icon or launch again to restore. Startup is opt-in.
- **Sources** shows live counts, log folders and the latest recorded Codex quota when present. Quotas can be stale.

### Local history and backups

Settings are stored in `%APPDATA%\AIUsageNet\dashboard.json`. The SQLite archive `usage.db` is enabled by default. It retains session statistics, request IDs, project names and times after logs are deleted. It excludes message text. A live session replaces its previous snapshot. Disabling history keeps the database on disk.

**Reports → Back up** writes plain JSON with all loaded usage, plans and dated prices. Keep this file private. **Restore** enables history and merges missing sessions, plans and rates. Existing entries take precedence. Copy prices.json, dashboard.json and settings.json separately to transfer all preferences and base prices.

## Language

The app opens in Turkish on Turkish Windows and in English everywhere else. Use the language menu in the top-right corner to switch at any time; your choice is saved in `%APPDATA%\AIUsageNet\settings.json`.

Numbers and dates follow the selected language (for example `1,234,567` and `Nov 6` in English, `1.234.567` and `06.11` in Turkish).

New dashboard pages use bilingual labels alongside the string table in `Localization.cs`.

## Supported tools

| Tool | Where it reads from | Status |
|---|---|---|
| Claude Code | `%USERPROFILE%\.claude\projects\**\*.jsonl` | Tested |
| Google Antigravity | `%USERPROFILE%\.gemini\antigravity\conversations\*.db` | Tested ¹ |
| OpenAI Codex CLI | `%USERPROFILE%\.codex\sessions\**\*.jsonl` (or `CODEX_HOME`) | Experimental |
| Gemini CLI | `%USERPROFILE%\.gemini\tmp\*\chats\*.json` | Experimental |
| GitHub Copilot CLI | `%USERPROFILE%\.copilot\session-state\**\events.jsonl` · session.usage_record | Local |
| OpenCode | `%USERPROFILE%\.local\share\opencode\opencode.db` · message table | Experimental |
| Cline, Roo Code, Kilo Code | VS Code globalStorage extension tasks with ui_messages.json | Experimental |
| Cursor, Windsurf | CSV or normalized JSON usage files | Import |
| Ollama | Saved final responses with prompt_eval_count and eval_count | Import |
| LM Studio | Saved responses with stats or OpenAI-compatible usage | Import |
| Aider | .aider.chat.history.md token summaries or normalized files | Import |

¹ Antigravity's log format isn't documented; the app reads it through reverse engineering. An Antigravity update may break this.

Choose a dedicated folder per tool on **Sources**. Imports default to `%APPDATA%\AIUsageNet\imports\<tool>`. They require saved files. For Windsurf and other tools without a supported native export, use this schema in JSON, JSONL or CSV. Input excludes cached tokens. Include a stable ID to deduplicate overlapping files. Avoid overlapping exports without IDs.

```json
{"id":"req-1","timestamp":"2026-12-17T09:00:00Z","model":"gpt-5.4","input":100,"output":25,"cache_read":40,"cache_write":0,"project":"demo","session":"s1"}
```

Aider summaries can be rounded and may lack a model. Project and timestamp coverage depends on the source. Provider icons come from [Lobe Icons](https://github.com/lobehub/lobe-icons) under the [MIT license](Assets/providers/LICENSE.txt).

## Installation

1. Download the latest `AIUsageNet-vX.Y.Z-win-x64.zip` from the [Releases](../../releases) page.
2. Extract it to a folder and run `AIUsageNet.exe`.

You don't need to install .NET; everything is included in the exe. Requires 64-bit Windows 10 or 11.

> The exe isn't code-signed, so Windows SmartScreen may show a warning the first time you run it. Click **More info → Run anyway** to open it.

## How the cost is calculated

The amount shown is an **estimate of what the same usage would cost at API prices**. If you use these tools through a subscription (such as Claude Pro/Max), this isn't what you actually pay.

- Prices are in USD per 1 million tokens and are stored in `%APPDATA%\AIUsageNet\prices.json`. Open it via **Pricing → prices.json**.
- GPT prices match exact model names and dated snapshots such as `gpt-5.4-2026-03-05`. Other models use the longest matching prefix.
- If `cache_read` is missing, it defaults to 10% of the input price.
- If `cache_write` is missing, Anthropic's rule applies: 1.25× the input price for 5-minute cache writes, 2× for 1-hour cache writes.
- Models with no price show "—" as their cost, and a "+" is added next to the total. Hover the total to see which models have no price.
- Each model needs numeric `input` and `output` rates. All rates must be finite and nonnegative. If the file or a rate is invalid, the app uses the default prices and shows the error in the status line.

To add a model:

```json
"my-model": { "input": 1.25, "output": 10.0, "cache_read": 0.125 }
```

OpenAI estimates use [standard short-context rates](https://developers.openai.com/api/docs/pricing/) and model pages such as [GPT-5.3 Codex](https://developers.openai.com/api/docs/models/gpt-5.3-codex). Long-context and service-tier adjustments are excluded. Anthropic and Google defaults reflect the November 2026 price list. New model keys are added automatically. Existing prices are preserved, so update them when rates change.

## Regression tests

Run `dotnet run --project Tests/AIUsageNet.Tests.csproj -c Release` on Windows. Tests use temporary logs and prices.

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
