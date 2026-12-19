# Changelog

What changed in each version of VERA. Versions follow [semantic versioning](https://semver.org) (MAJOR.MINOR.PATCH; 0.x while the program is
still taking shape). The number is set in one place, `<Version>` in `Vera/Vera.csproj`; a test checks that it matches the newest entry here.
To release: raise the number, add the entry, commit, and tag the commit `v<version>`.

## [0.8.0] - 2026-12-20

### Added
- Statistics tab (next to Usage & cost): how many mails there are. *Per day* for the days VERA reads (what it has stored: received and sent, and
  what became of each mail - the model, a fast rule, or still waiting - next to what Outlook holds on that day). *Per week* for six months, as a
  chart and a table. The weekly numbers are counted in Outlook in ALL folders - the Inbox, Sent Items, the Archive, the Online Archive and the
  other folders - so a mail that was moved to an archive still counts in the week it was sent. (Counting only the folders VERA reads would have made
  the older weeks look empty: in a real mailbox most mail older than two months lies in the Online Archive.) Deleted Items, Junk, Drafts and the
  Outbox are not counted. Only counting: no mail text is read and nothing costs money.
- The count runs in the background (about half a minute for 3,000 mails) when the tab is opened and the numbers are older than 12 hours, or on
  "Count again". The result is kept, so the tab opens at once; a failed count keeps the numbers of the last good one and says so.

## [0.7.0] - 2026-12-19

### Added
- Projects: every kind of badge has its own color (new, in progress, waiting for others, resolved, unknown, parked), with a legend above the list.
  The colors can be changed under Settings > Badge colors (kept in the browser). The project badge in Today uses the same colors.
- Projects: the badge *N on you* shows which projects have something that is yours to do (overdue, due soon or on you). The state badges describe
  the project, not your part: in a real mailbox 10 of 12 "in progress" projects had nothing for the owner, and one "waiting for others" project had.
  A new filter *Something on you* lists just those projects.

## [0.6.0] - 2026-12-19

### Changed
- The "Tidy up" tab is gone; nothing it did was dropped. All of its candidates were findings that Today already lists, so it is a lens on Today
  now: the chip *Probably done - tidy up* groups them by the same three rules (you replied / long overdue / old with nothing new), with tick
  boxes, "Select all in this group", *Mark done*, *Not relevant*, *Snooze 7 days* and the undo bar. Old links to `#tidy` open that lens.
- Projects: a project is one compact line (name, state, quiet time, last mail, counts); the category, the people and the description are in
  its details. The details no longer list the findings Today shows a second time: *Show them in Today* opens Today narrowed to the project.
  What Today leaves out (a parked project or thread, snoozed findings, expired notices) is still listed in the details, because nothing else shows it.
- Today: the project badge of every finding is a button that narrows Today to that project; a chip *Project: ... x* removes the filter.
- The numbers agree: a project says "22 open (22 hidden from Today)" instead of a count that Today does not show.

## [0.5.0] - 2026-12-19

### Changed
- The "Morning brief" tab is gone; nothing it showed was dropped. Its finding lists were the same rows as Today (in a measured case 19 of 19), so
  they are now a lens on Today: a bar "Since the morning brief of ..." with the chips *New in the brief*, *Back from parked* and *Waiting, past
  due - nudge* that narrow the list, and a "new" badge on the rows the brief found.
- The run status, "Run now", the Outlook draft button and the run history are at the top of the Reports tab (now "Reports and the morning run").
  The Backups card moved to Settings. The reports themselves are unchanged.
- Old links to `#brief` (also in drafts that are already in your Outlook) open Today; the links in new Outlook drafts point to Today.

## [0.4.1] - 2026-12-19

### Fixed
- With "all network interfaces" (0.0.0.0) chosen, the program listened on the network but turned away every other computer with "Invalid
  Hostname": ASP.NET's `AllowedHosts` list only knew the names of this computer. It now accepts any host name, but only in that case; with
  the default (this computer only) the list still protects the page.

## [0.4.0] - 2026-12-19

### Added
- Version information: the version is shown in the page header and under Settings > About VERA (build revision, build time, runtime, whether
  the build contained uncommitted changes). It is also written to the log at every start and returned by `/api/meta` and `/api/status`.
- Settings > Address of the installed app: a new choice, `0.0.0.0` (all network interfaces), for people who want to open VERA from another
  computer. There is no login, so it needs an explicit confirmation, the page warns for as long as it is active, and the status strip says
  "Reachable from the network - no login". The default stays this computer only.
- This changelog.

### Changed
- Installing again keeps the chosen address (host); only the port chosen at installation still wins over an older choice made in Settings.

## [0.3.0] - 2026-12-19

### Added
- Conversation context for the analysis: the stored summaries of the earlier mails of the same conversation, and the decisions of its
  project, are given to the model (no extra model call). A short reply is understood, and the thread keeps its project name.
- Replaced decisions: a mail can replace an earlier decision (only one the model was shown). The old one stays on record and is flagged as
  replaced in reports.
- Project memory: Projects > Details > "Write summary" writes up one project from what is stored, for about 2 cents, with a mail id for every
  statement.

## [0.2.0] - 2026-12-19

### Added
- One definition of who the owner is (Settings > Who you are, `appsettings.json`, or the sent mails) for the prompts, the Today list, the
  reports and the drafts.
- CC is read from Outlook and stored; the analysis knows whether the owner is sender, direct recipient or only in copy.
- Findings carry their involvement (owner does / owner waits / others only). Findings of other people in mails the owner only reads along
  appear apart ("Not for you").
- A mail closes a finding only within the same conversation or project; otherwise the finding stays open with a "maybe answered by" hint.
- `Vera.Tests`: unit tests, and a live evaluation of made-up mails that runs only on request.

### Changed
- Prompt: one matter is one finding, a request to several people is one finding, quoted history yields no findings, "take care of" means
  clarify rather than deliver, and findings speak of the owner as "you".

## [0.1.0] - 2026-12-17

### Added
- First public version: Outlook reader (classic Outlook, COM), analysis into topics, projects, parties and findings, Today, Tidy up,
  Projects, Morning brief, reports, People, Rules, Fast rules, Review, reply drafts (never sent), usage and cost, rotating backups, installer.
