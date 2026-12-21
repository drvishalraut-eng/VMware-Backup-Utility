# White Coat Foundry - VM Backup Utility

![License: GPL v3 or later](https://img.shields.io/badge/license-GPL%20v3%20or%20later-orange) ![Made with Claude](https://img.shields.io/badge/made%20with-Claude-blueviolet) ![Built for VMware Workstation 15](https://img.shields.io/badge/built%20for-VMware%20Workstation%2015-blue)

**Made for VMware Workstation 15 (Pro).** Other versions have not been tried.

- Download: [WCF-VM-Backup.exe (v1.0.0)](https://github.com/drvishalraut-eng/VMware-Backup-Utility/releases/download/v1.0.0/WCF-VM-Backup.exe)
- Repo: https://github.com/drvishalraut-eng/VMware-Backup-Utility

Backs up your VMware Workstation 15 **shared VMs** to a local drive with the least downtime possible.
One portable file: `WCF-VM-Backup.exe` (self-contained .NET 8, no installer). Windows Server 2016 / 2022, x64.

## Tested on

Developed and tested on a Dell R620 home lab running Windows Server 2016 and VMware Workstation 15 Pro, with 3 production VMs and several project VMs. It is one setup, so try it on a VM you can afford to have offline first.

## ELI5: how to use it

1. **Copy** `WCF-VM-Backup.exe` to a folder on the server (e.g. `D:\Tools\VMBackup`). It will create `settings.json` and a `logs` folder right next to itself.
2. **Run it** (right-click, Run as administrator).
3. Fill in the top box:
   - **Backup destination**: a folder on a *different* drive from your VMs. UNC/mapped shares are not recommended for scheduled runs.
   - **vmrun.exe**: usually already right.
   - **Host user / password**: the Windows login that VMware Workstation Server uses for shared VMs. The password is stored encrypted (DPAPI, machine scope), never in plain text.
4. Click **Refresh VMs**. Every VM VMware knows about appears in the list.
5. **Decide each VM** in the *Status* column:
   - **Protected** = on the whitelist, backed up every run.
   - **Ignored** = temporary / lab / not essential, skipped (old backups are kept).
   - **New** (yellow) = just discovered. It gets **one** safety backup, then waits for you to choose Protected or Ignored. The *Notes / hints* column tells you why a VM may be temporary (name like `tmp-*`, many snapshots, no VMware Tools...).
   - Optional **Expires**: a Protected VM flips to Ignored after that date (for short projects).
6. Click **Dry run** first. It lists everything it *would* do (stop, copy, verify, start) and changes nothing. Read the log.
7. Tick the VMs in **Run now** and click **Back up ticked VMs**.
8. Optional: **Schedule...** creates a Windows Task Scheduler job (default Sunday 02:00, runs as SYSTEM, so run the app as Administrator to create it). **Email alerts...** is off by default.

Click **About** to see the version and what the tool does.

## Wizard and advanced view

The app opens in the **wizard** (switch with *Advanced view* / *Wizard view*; the choice is remembered). Both views use the same `settings.json`.

1. **VMs** - shared VMs from VMware first. *Find more VMs on disk...* scans drives you choose for `.vmx` files VMware does not list, skipping locations you exclude. Disk-found VMs are never stopped or started and are refused if `.lck` files exist. *Connection...* sets vmrun and host login.
2. **Destination** - folder, copies to keep, free-space verdict, and a small disk check: Windows drive health (wear, temperature, uncorrected errors, SMART-style status where the disk exposes it) plus a write/read-back test with a temporary file that is deleted afterwards. A red result blocks *Next* unless you tick the override.
3. **Schedule** - optional recurring job (every day or one weekday) with an *allowed window*. A scheduled run will not start a VM it expects cannot finish before the window closes (it learns your disk speed from earlier backups; the first run is allowed). 12:00 AM is midnight, 12:00 PM is noon. Creating the job needs Administrator rights.
4. **Options** - turn VMs back on after backup (on by default; switching it off asks for confirmation), checksum of `.vmdk` files (CRC32 fast or SHA-256 strongest, off by default), shutdown timeout, hard power-off (off by default).
5. **Review** - *Dry run*, *Save settings*, or *Save and back up now* (opens the transfer window).

## Look and feel

- **Day / night mode:** click the sun/moon switch at the top right. With no choice made it follows Windows' app theme; your choice is saved in `settings.json` (`ThemeChoice`: `auto`, `day`, `night`).
- **Space check:** under the destination box. It updates when you pick a folder, tick VMs or refresh. Green = all kept copies fit, amber = this run fits but not every kept copy, or tight, red = not enough room or the destination is inside a VM folder.
- **Transfer window:** opens on a real run (not a dry run). Shows the step (Shutdown, Copy, Verify, Restart), progress, speed, time remaining, a throughput graph, the queue and a running log. *Pause* freezes the copy (the VM stays off); *Cancel after this VM* lets the current VM finish and restart, then skips the rest. Progress is measured from what has landed in the destination, since robocopy cannot report bytes inside one file.

## What happens to each VM

1. Free-space check (skip the VM if there is no room, size + 5% headroom, min 1 GB).
2. `vmrun stop soft`, wait up to the timeout (default 5 min). Hard stop only if you enabled it.
3. Confirm the VM is off and no `.lck` folders remain. If not: **refuse**, do not copy.
4. `robocopy /MIR /R:2 /W:5` to `<dest>\<VMname>\<yyyyMMdd-HHmm>\` with a log in `logs\`.
5. Verify file count and total size (optional SHA-256 of every `.vmdk`).
6. Start the VM again (`vmrun start nogui`) and wait until it answers ping (or a TCP port, e.g. 22).
7. Retention: keep the last N *verified* backups (default 3); older ones are deleted only after the new one verified.

VMs that were already powered off stay off. A VM that was running is **always** started again, even after an error.

## Safety

- Source files are never deleted or modified. The destination is refused if it is inside, or contains, a VM folder.
- Only folders named `yyyyMMdd-HHmm` that carry a verified marker file are ever deleted by retention.
- A lock file prevents two runs at once.
- SHA-256 compares source and copy while the VM is still off, so it **adds downtime**. Off by default.

## Command line

```
WCF-VM-Backup.exe --run         scheduled/headless backup (Protected VMs + one-off for New ones)
WCF-VM-Backup.exe --dry-run     show what would happen, change nothing
WCF-VM-Backup.exe --list-new    refresh the VM list and print states
```
Exit code 0 = no failures.

## Settings (`settings.json`)

Key items: `Destination`, `ShutdownTimeoutSec`, `AllowHardStop`, `VerifyHash`, `RetentionCount`, `BootWaitSec`, `TempNamePatterns`, `Datastores`, and per-VM `Order`, `Retention`, `VerifyHash`, `ProbeHost`, `ProbePort` (0 = ping), `Expires`.
Shared VMs are listed by vmrun as `[standard] name/name.vmx`; `Datastores` maps `standard` to its folder (default `C:\ProgramData\VMware\VMware Workstation\Shared VMs`). **Check this matches your server.**

## Troubleshooting

- *"vmrun list failed"*: check Host URL, user and password, and that the **VMware Workstation Server** service is running.
- *"did not shut down cleanly"*: VMware Tools missing or the guest is hung. Fix the guest, or enable hard stop (risk of data loss).
- *Guest never answers*: Windows guests often block ping. Set `ProbePort` (e.g. 3389 or 22) for that VM.
- Scheduled runs use SYSTEM: use a local drive or UNC path, not a mapped letter.

## Build

```
cd src
dotnet publish -c Release -o ..\dist
```
Requires the .NET 8 SDK. Output: `dist\WCF-VM-Backup.exe`.

## Known limits

Tested here only against a fake `vmrun` (`tests\fake-vmrun.cmd`) on Windows 10. Real WS15 output (`list`, `listRegisteredVM`, datastore path form) must be confirmed on your server with a **Dry run** first. The mail path was not tested.

## Tray, watcher and notifications

Open **Background...** (advanced view) or **Tray, start with Windows, watcher, notifications...** (wizard, Options page).

- **Start with Windows**: adds a per-user start-up entry that opens the app straight into the tray (no Administrator needed).
- **Minimise to tray / keep running when I close the window**: the tray icon stays; right-click it for Open, Back up now, Show progress, Exit.
- **Watcher**: starts your schedule (day and start hour from the Schedule page, plus the allowed window) from the tray, no Task Scheduler entry needed. A missed start is caught up while the window is still open. Every 10 minutes it also checks VMware for VMs it has not seen and tells you.
- **Notifications**: Quiet (failures only), Normal (start, finish, problems, new VMs) or Talkative (every step, with 25/50/75 % copy milestones). Talkative is the default. Use **Send a test** to check that Windows shows them.

## If the VM list is empty: Log dump

Click **Log dump** (wizard page 1, advanced bottom bar, or the tray menu). It creates `WCF-log-dump-<time>.zip` next to the exe with recent logs, the raw answers of several vmrun list commands, VMware services and ports, the datastore folders, your settings (passwords removed) and system info. Send that one file. It only runs list commands; nothing is started or stopped.

## Drive health

The **Drive health** card on the home screen (wizard page 1, advanced right column, and the tray menu) opens a separate window listing every attached drive with health, wear, temperature, errors and when it was last checked. Nothing runs by itself: **Scan all drives** reads Windows storage (a few seconds), and **Test speed** on a drive writes and reads back a 192 MB temporary file, only when you click it. RAID and virtual disks usually do not expose health and are shown as Unknown.

Before a manual backup, any drive not checked for 7 days (or never) gets a nudge: check now, skip, or cancel. If the backup drive then reports a problem, you are asked again before the run starts. Unattended runs from the tray only send a notification. A failed run or an empty VM list also saves a log dump automatically.

## Copy engine

The built-in engine reads each source file once, writing in 4 MB blocks while the next block is already being read. Small files copy four at a time. When the checksum option is on, the `.vmdk` checksum is calculated from the same bytes as they are read, so the source is read once and only the copy is read again to verify it. The source is never changed or deleted. Set `"CopyEngine": "robocopy"` in `settings.json` to go back to robocopy. Each run logs the time spent in shutdown, copy, verify and restart, and the transfer window shows the same times on its phase chips.

## Order of a run

With more than one VM selected, the run goes in three steps: (1) the VMs that are running are shut down one after another in run order, and each is confirmed down (vmrun says off, its address stops answering ping, its lock folders are gone) before the next is stopped; (2) every VM is copied and verified; (3) the VMs that were running are started again in reverse order. VMs that were already off are never stopped or started. Set `"ShutdownAllFirst": false` in `settings.json` to go back to one VM at a time (stop, copy, start, next).

## License

VM Backup Utility is free software under the **GNU General Public License v3.0 or later**. See [LICENSE](LICENSE).
It comes with no warranty. The code, documentation and the project website (`docs/index.html`) were generated with
Claude (Anthropic) and directed and tested by White Coat Foundry. See [about/](about/README.md).
