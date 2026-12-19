# VERA - Virtual Email Routing Assistant

VERA reads your Outlook mail, sorts it into categories and projects, keeps track of decisions and next steps, and tells you each
morning what needs you. It answers the questions "what is open, what is overdue, who am I waiting for?" so you do not have to search your
inbox for them. A language model does the reading; **you stay in control: VERA never sends a mail and never deletes one.**

It is a personal tool, not a service: one Windows user, one mailbox, everything stored on your own computer.

## What it does

| | |
|---|---|
| **Today** | Open findings from your mails: overdue, due soon, on you, waiting for others, and - apart - what is other people's business (you only read along, e.g. in copy). Per finding: open the mail, mark it done, park it until something new arrives, snooze it, or draft a reply. Chips narrow the list to what the morning brief found, to one project, or to the **tidy-up** candidates: findings that are probably handled (you replied in the thread) or stale, which you tick and mark in one go (every batch can be undone). |
| **Draft reply** | The model writes a reply for you to review (in the language of the thread, in your tone). Outlook creates it as a draft with its own recipients and your signature. Nothing is sent. |
| **Projects** | Every project the mails mention, one line each: state, how long it has been quiet, open findings (and how many of them Today leaves out), who is involved. Colored badges (colors adjustable) show the project state, and *N on you* shows which projects have something that is yours to do. Rename or merge to fix drifting names. **Summary**: one click writes the project's memory (goal, what is settled, current and replaced decisions, open questions, your part) from what VERA already stored, for about 2 cents. |
| **Morning brief** | Once a day: analyze new mail, write the daily (and weekly) report, and leave a summary as a **draft** mail to yourself. What it found is a filter on **Today** ("Since the morning brief": new, back from parked, nudge); run status, history and the draft button are on the Reports tab. |
| **Automatic check** | Optionally checks for new mail every few minutes and analyzes it. |
| **Reports, People, Rules, Fast rules, Review** | Reports as Markdown; a directory of people and organizations; your own rules; patterns that sort template mails without the model (free); a queue for mails the model was unsure about. What you teach is kept. |
| **Usage & cost** | Every model call is recorded; estimated cost per mail, per report, per day. |
| **Statistics** | How many mails there are: per day for the days VERA reads, and per week for six months in all folders of the mailbox (also the Archive and the Online Archive). Counting only, free. |
| **Settings** | Who you are, check interval and hours, how many days *Re-analyze all* reads, the morning run, backups, the address (host and port) of the installed app, version information. |
| **Status strip** | Always visible: a growing ring while VERA answers (it stops and turns red when it does not), what it is doing, the last check, the next check. |

## Principles

- **Drafts, never sending.** The only things VERA writes into your mailbox are drafts. It never calls *Send*, never deletes, never replaces.
- **Consent first.** Real mail content goes to the model only if you set `Assistant:AllowRealMailToModel` to `true` yourself, in a file, after you have
  checked your data policy. Optionally `Assistant:RequiredModelSuffix` restricts it to certain model names (for example zero-data-retention variants).
- **Local.** The database, reports, backups and logs live in `%LOCALAPPDATA%\VERA`. By default the program listens on this computer only (127.0.0.1,
  localhost or [::1]): there is no user management. You can choose `0.0.0.0` (all network interfaces) under Settings > Address of the installed app, after
  a confirmation; then anybody who can reach the port can use the page, and VERA warns for as long as that is active. Requests that a web page on another
  site sends to it are refused.
- **Untrusted mail.** Mail text is treated as data, never as instructions to the model; suspicious mails are flagged.
- **Explicit costs.** Everything that spends money is off until you switch it on, and the page shows the expected cost next to the switch.

## Requirements

- Windows, the **.NET 10 SDK** (Visual Studio 2022/2026 or `dotnet`), and for a real mailbox **classic Outlook** (the mail reader uses COM;
  the "new Outlook" has no COM interface). The reader sits behind `IMailSource`, so another source (Microsoft Graph, .eml files) can be added.
- An Anthropic API key in the Windows user environment variable `ANTHROPIC_API_KEY` (and `ANTHROPIC_BASE_URL` if you use a gateway). Start Visual
  Studio after setting them.

## Try it on fictional mail

1. Open `VERA.sln`, choose the launch profile **VERA - sample data (fictional mails)**, press F5. The page opens on http://127.0.0.1:5081.
2. Press **Analyze new mails**. 21 invented mails are analyzed (a few cents), including a phishing mail and a prompt-injection attempt.

## Use your real mailbox

1. Copy the templates and adapt them (the copies are ignored by git):
   - `Vera/appsettings.Outlook.template.json` to `Vera/appsettings.Outlook.json`: extra mailboxes or folders to read, the model, the consent flag.
   - `Vera/config/owner-profile.template.md` to `Vera/config/owner-profile.md` (or `%LOCALAPPDATA%\VERA\config\owner-profile.md`): **describe yourself**.
     Your role, what is and is not yours, who is who, standing decisions, which mails are noise. This is what makes the classification good.
   - `Vera/config/topics.template.json` to `Vera/config/topics.json`: your categories, each with a description, and how they appear in reports
     (`reportStyle`: full, brief, count; `projectMode`: create, existing, none).
2. Set `AllowRealMailToModel` to `true` when you have cleared the data policy question.
3. Choose the profile **VERA - Outlook mailbox** (port 5080) and press F5, with classic Outlook running.

The **Settings** tab shows which profile and category files VERA actually uses, and warns when it is still on the neutral templates.

## Install it (starts with Windows)

Double-click `install.bat`. It asks for the port (default 5085: ASP.NET's own default 5000 is often taken), publishes the program to
`%LOCALAPPDATA%\VERA\app`, adds a shortcut to your Startup folder (starts **hidden** when you log in, no administrator rights) and a Start menu entry,
and starts it. Run it again after every code change. `uninstall.bat` removes the program and the shortcuts and leaves your data alone.

- It is a hidden program in **your** session, not a Windows service: a service cannot reach the Outlook you are logged on with.
- A development session and the installed copy can run together on the same database; only one of them does the scheduled work.
- There is no console window: the log is `%LOCALAPPDATA%\VERA\logs\assistant-<date>.log`.
- The address (host, port) can be changed later on the Settings tab; the installed app restarts itself.

## Data, backups, cost

- One backup of the database per day (14 days, then one per week for 8 weeks), plus one before every *Re-analyze all*. Restore: end the program, copy a
  backup over `vera.db`, start it again. Backups contain your mail text; they stay in `%LOCALAPPDATA%\VERA\backups`.
- Analysis costs roughly 3 cents per mail with a mid-size model; prompt caching makes runs of three or more mails about a third cheaper.
  *Re-analyze all* shows an estimate first and makes a backup. Prices are configurable (`Pricing` in `appsettings.json`).
- What leaves your computer: the text of the mails that are analyzed, drafted or summarized, to the model you configured. Nothing else.

## Configuration reference (`appsettings*.json`, section `Assistant` unless noted)

| Key | Meaning |
|---|---|
| `MailSource` | `Outlook` or `Json` (the fictional sample mails) |
| `AllowRealMailToModel` | consent flag for real mail (default `false`) |
| `RequiredModelSuffix` | optional: real mail only to models whose name ends in this |
| `Model`, `PromptCaching`, `ReportLanguage` | model, cache markers, report language |
| `OwnerName`, `OwnerAliases`, `OwnerAddresses` | optional: who you are. Empty = VERA reads it from your sent mails. What you type on the Settings tab ("Who you are") wins over these |
| `ProfileFile`, `TopicsFile` | relative paths; looked up in `<data folder>`, then next to the program, then the `*.template.*` file |
| `DataDirectory`, `DatabasePath`, `OutputDir`, `BackupDir` | override locations |
| `BackupKeepDays`, `BackupKeepWeeks`, `LogKeepDays` | retention |
| `Outlook:DaysBack`, `IncludeSent`, `IncludeSubfolders`, `ExtraFolders`, `ExtraMailboxes`, `ArchiveFolder` | what the Outlook reader reads |

The check interval, the re-analyze window, the morning run and the address are settings in the database, edited on the Settings tab.

## Tools

`Vera.Tests` holds the tests: `dotnet test Vera.Tests` runs the plain-code ones (who you are, which findings concern you, when a mail may
close a finding, how Today sorts them) in about a second and for free. The live evaluation asks the real model about nine made-up mails
(about 25 cents) and only runs when you ask for it: `$env:VERA_LIVE_EVAL=1; dotnet test Vera.Tests --filter Category=Live`. Use it after
every change to a prompt.

`VERA.Tools.sln` holds two read-only probes that print counts only, never mail content: `OutlookProbe` (can classic Outlook be read? `-- --folders` lists
the folders and which ones VERA reads) and `GraphProbe` (does Microsoft Graph work for the mailbox?). `tools/publish-check.ps1` lists what git would
publish and scans it for private terms (see "Contributing").

## Versions

VERA uses [semantic versioning](https://semver.org) (0.x while it is taking shape). The number is set in `<Version>` in `Vera/Vera.csproj` and
shown in the page header and under Settings > About VERA, together with the git revision it was built from (`-dirty` = built with uncommitted
changes). `CHANGELOG.md` lists what each version brought; a test checks that it names the current version. To release: raise the number, add the
changelog entry, commit, and tag the commit `v<version>`.

## Contributing

Keep your own profile, categories and Outlook settings out of the repository: they are in `.gitignore`, and the `*.template.*` files are the shared
versions. Before you push, run `powershell -File tools\publish-check.ps1`; put your employer, colleagues and customers into
`.publish-blocklist.local.txt` (also ignored) so the check can find them. Private notes for working on the code belong in `DEV-NOTES.local.md`.

## Limits

Windows and classic Outlook only; the quoted-text heuristics know English and German; no user management (hence this computer only, unless you open it on purpose); a model can be wrong:
VERA proposes, you decide.

## License

VERA is released under the [MIT License](LICENSE).
