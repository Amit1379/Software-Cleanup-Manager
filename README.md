# Software Cleanup Manager v5.2 - clean uninstaller

Its main job is the **clean uninstall**: run the app's own uninstaller, then find and remove what it
left behind (folders, registry keys, shortcuts, startup entries, services, scheduled tasks), with every
removal reversible.

A secure rewrite of `InstalledSoftwareManager.ps1`. The legacy script is kept for reference.
[CRITIQUE.md](CRITIQUE.md) explains why it was replaced.

Up to v5.1 the app was called **Installed Software Manager**. See [Renamed from Installed Software
Manager](#renamed-from-installed-software-manager) for what that changes on a machine that ran it.

## Download
Get `SoftwareCleanupManager.exe` (or the MSIX and its certificate) from
[Releases](https://github.com/Amit1379/Software-Cleanup-Manager/releases/latest).

## Artifacts (`dist\`)
| File | What |
|---|---|
| `SoftwareCleanupManager.exe` | Standalone, ~170 KB. Needs only the .NET Framework 4.8 that ships with Windows 10/11. |
| `SoftwareCleanupManager.msix` | The same EXE, packaged. Unsigned unless you build with a certificate (see below). |

## How it works
1. **The browser window runs with standard rights.** It lists HKLM 64/32-bit entries and every
   loaded user hive, and runs a safety check on each one.
2. **Clean uninstall checked…** starts the tool again in broker mode with `runas`, so **UAC asks for
   administrator approval every time**. Only registry *references* are passed across; the broker
   re-reads and re-validates everything itself.
3. The elevated window shows the **confirmation**: exact command, signer and warnings. *Cancel* is
   the default. More than one app, any warning, or Silent means you must type `UNINSTALL`.
4. Uninstallers run one at a time. The tool tracks each one's whole process tree (Job Object),
   waits out MSI-busy, and checks the registry afterwards to confirm the removal.
5. **Leftover scan.** Before each uninstaller runs, the tool records the app's footprint: its
   install folder, its uninstaller's folder (only if that clearly belongs to the app), and its
   names. After the batch, it rescans against the post-uninstall state, but only for apps whose
   removal was **confirmed**. It looks for:
   - **Folders** named after the app in Program Files (both), ProgramData, and your AppData
     Roaming/Local/LocalLow/Programs, including the `<Vendor>\<App>` form.
   - **Registry keys** `Software\<App>` and `Software\<Vendor>\<App>` in HKLM (64 and 32-bit) and HKCU.
   - **Shortcuts** in the Start menu and on the desktop (all-users and yours) that point into the
     app's folders. The `.lnk` target is read raw, never resolved.
   - **Startup entries** (`Run` / `RunOnce`, HKLM and HKCU) that start something inside the app's folders.
   - **Services** whose binary sits in the app's folders. They are pre-ticked only if the binary is
     gone. Drivers are never pre-ticked.
   - **Scheduled tasks** (outside `\Microsoft`) that run something inside the app's folders.
6. **Review.** A window lists every leftover with why it was found. Close matches are pre-ticked.
   Orange rows (still-present services, drivers, matches by a shortened name such as "Python" from
   "Python 3.14") are left for you to decide. Nothing goes until you press **Remove checked** and
   confirm. *Keep everything* is always available.

Every removal is reversible:
- Folders and shortcuts are **moved** into the quarantine by handle, so a junction can't redirect them.
- Registry keys, startup values, services (`reg export` of the service key) and tasks (the task
  XML) are **backed up into the quarantine first**, then deleted.

Empty vendor folders, vendor keys and Start-menu folders left behind are tidied up.

Blocked outright: another user's per-user apps, uninstallers that non-admins can modify,
tampered/revoked signatures, UNC/relative/unquoted-ambiguous paths, `NoRemove` entries.
Per-user apps run **de-elevated as you**, never as admin. Their leftover scan is limited to *your*
items (HKCU, your AppData and your shortcuts), removed with your rights. A per-user registration,
which you can edit without admin rights, can never point the elevated tool at machine-wide folders,
keys, services or tasks. Folders shared with another installed app, or containing another app's
uninstaller, are refused, and so are names claimed by another app. Protected locations (Windows,
profile roots, Program Files itself, `ProgramData\Microsoft`, Package Cache, Common Files, WindowsApps)
are never touched.

### Main window
- The header explains what a clean uninstall does. A blue strip under it means **Dry run** is on.
- **Top row:** the main action, **Clean uninstall (N)…**, with its options **Remove leftovers**,
  **Silent** and **Dry run**. On the right are **Force remove…**, **Find leftovers…**,
  **Quarantine…** and **More** (details, CSV export, log folder).
- **Second row:** search, a filter (*Ready to uninstall*, *Needs caution*, *Blocked*, *Installed for
  me*, *Installed for all users*, *Checked*), **Refresh**, and **Check all shown / Uncheck all**.
- **List:** each app shows its icon, size, install date, who it's installed for, and a
  **Ready / Caution / Blocked** label with the reason. Point at that label for the full list of checks.
  Icons are read from the app's registered icon file as an image only; nothing is run.
- **Right-click an app** for details, check or uncheck, open its install folder, copy its name, or
  uninstall or force-remove just that app (with the same confirmation as always).
- **Keys:** Ctrl+F search, Esc clears the search, F5 refresh, Space checks or unchecks the selected
  row, Enter opens details. Double-click also opens details and never uninstalls.
### Options
- **Remove leftovers**: **on by default** (this is the clean uninstall). Untick it for a plain uninstall.
- **Force remove…** is for broken entries, where the uninstaller is missing, damaged or keeps
  failing. The vendor's uninstaller is **never run**. Instead:
  1. After UAC, you type `FORCE`.
  2. The Apps (Uninstall) entry is backed up to the quarantine and deleted.
  3. The usual leftover scan and review follow: folders, keys, shortcuts, startup entries,
     services and tasks.

  Every step can be restored from **Quarantine…**, and restoring the entry makes the app show up
  in Apps again. Force remove is refused for `NoRemove` entries (Edge, for example) and for other
  users' per-user entries. It shows a caution when the uninstaller looks usable (a normal clean
  uninstall is better then) and for MSI products, where Windows Installer's own registration stays
  behind. **Dry run** also previews force removal.
- **Find leftovers…** finds what apps that are **already uninstalled** left behind. With *Dry run*
  ticked it is a preview without UAC; otherwise it asks for UAC and opens the same review window.
  - **Broken references, pre-ticked:**
    - Start-menu and desktop shortcuts whose target no longer exists.
    - `Run`/`RunOnce` startup entries whose program is gone.
    - Services whose program is gone. Drivers are never pre-ticked.
    - Scheduled tasks whose program is gone.
    - Apps entries whose uninstaller **and** install folder are both gone.

    Targets inside Windows and on removable or unavailable drives never count as gone.
  - **Not linked to any installed app, listed but not pre-ticked (empty folders are):** top-level
    folders in Program Files, ProgramData and your AppData, plus `Software\<same name>` keys.

    A folder counts as linked, and is hidden, when any of these is true:
    - Its name matches an installed app, a publisher or a program still in use (`Code.exe` covers
      `Roaming\Code`).
    - It contains an installed app or anything that still exists and is used by a shortcut,
      startup entry, service or task.
    - It is on PATH.
    - It is a known Windows or .NET folder.

    Whatever is left may still be a portable tool, a dev cache or data you want, so check it.

  - **Drivers and services:**
    - **Driver packages** (third-party `oem*.inf` in the driver store) that no device uses. A package
      counts as used when any device, plugged in or not, is bound to it. **Older versions** that a
      newer package of the same driver has replaced are pre-ticked. Other unused packages are listed
      unticked, because the hardware may just be unplugged. Extension, software-component and
      printer packages, and Microsoft's own packages, are never offered. Removal runs
      `pnputil /export-driver` into the quarantine, then `pnputil /delete-driver` **without**
      `/force`, so Windows itself refuses a package that is in use. Restore re-adds it with
      `pnputil /add-driver`.
    - **Third-party services and drivers** that nothing uses are listed unticked. A service counts as
      used when:
      - a device or device filter uses it,
      - it sits in an installed app's folder, or a folder on its path matches an installed app or
        publisher,
      - it belongs to a driver package that is still installed, or
      - it ships with Windows (owned by a Windows INF, or Microsoft or no vendor inside Windows).

      Boot and system-start drivers whose file still exists are never offered. Removal backs up the
      service key, stops the service and deletes it.
  Removal works the same way as a clean uninstall: quarantine or backup first, restorable,
  with your items handled under your own rights.
- **Dry run**: the button becomes **Preview clean uninstall…**. It opens the same evaluation the elevated
  confirmation uses: the exact command, whether it runs as admin or as you, the signature, blocks,
  cautions, and how many leftover items belong to each app right now. **Double-click** an app to
  list them. Scheduled tasks are only readable during the elevated run. Nothing runs, nothing
  changes, and no UAC prompt appears. **Save report…** exports it all to CSV. It runs with your
  rights, so other users' per-user apps aren't visible. The real run re-checks everything anyway.
- **Silent**: uses the vendor's quiet command, or `/qn` for MSI. Off by default.
- **Quarantine…** (top right): asks for UAC. It then lists every quarantined item with its type,
  owner, size, file count, date and original location. Machine items live in
  `%ProgramData%\SoftwareCleanupManager\Quarantine` (or `X:\SoftwareCleanupManager.Quarantine`
  on other drives); yours live in `%LOCALAPPDATA%\SoftwareCleanupManager\Quarantine`. Check the
  items you want, then:
  - **Restore checked…**: moves folders and shortcuts back to where they were. Registry keys and
    startup entries are re-imported, and a service's registration is re-imported (it is active
    after a restart). A task is re-created from its XML. A missing parent folder is created. It never
    overwrites an existing folder and never restores through a junction. The move is relative to
    the pinned parent-folder handle, so it can't be redirected. Per-user items, including their
    registry import, are restored with your rights only. Restoring files doesn't re-register the
    app in *Apps*. Reinstall it if you need that.
  - **Delete checked permanently**: you must type `DELETE` first.

  Folders quarantined by earlier builds have no recorded origin and can only be deleted.

  When deleting: The delete never follows a
  junction or symlink: links are removed as links and their targets are untouched. It never changes
  attributes or permissions of hard-linked files. Each machine-quarantine folder is made admin-only
  (by handle, with no inheritance propagation) before it is emptied, so nothing can be swapped in
  mid-delete. Your own per-user quarantine is emptied with your rights only. Quarantine roots with
  unsafe permissions are skipped and reported.

Logs (admin-only folder, verified at each start): `%ProgramData%\SoftwareCleanupManager\`.

### Renamed from Installed Software Manager
- **Data folders:** where an old `InstalledSoftwareManager` folder already exists (in `%ProgramData%`,
  `%LOCALAPPDATA%` or `X:\InstalledSoftwareManager.Quarantine`) and no new one does, the app keeps
  using the old folder. Nothing is moved, so old logs, registry backups and quarantined items still
  restore. The Quarantine window lists items from both the old and the new folders.
- **MSIX:** the package identity is now `SoftwareCleanupManager`, so it installs as a separate app.
  Uninstall the old *Installed Software Manager* package yourself.
- **Signing:** the default publisher stays `CN=InstalledSoftwareManager Dev`, the subject of the
  existing dev certificate, so it needs no new certificate or new Trusted People import.

## Build
```powershell
.\build.ps1
```
```powershell
.\build.ps1 -CreateDevCert
```
```powershell
.\build.ps1 -CertThumbprint <thumbprint> -Publisher "CN=Your Org, O=Your Org, C=US"
```
Requires csc.exe (included with Windows). The MSIX also needs makeappx and signtool from the Windows 10/11 SDK.

### Installing the MSIX
An MSIX installs only if it is signed by a certificate the machine trusts. For a dev certificate,
an **admin** imports `dist\SoftwareCleanupManager-dev.cer` into
*Local Machine → Trusted People* and then double-clicks the `.msix`. The package uses the
restricted capabilities `allowElevation` and `unvirtualizedResources`, so it is for
sideloading/Intune only, not the public Store.

## Developer diagnostics (non-destructive)
```powershell
.\dist\SoftwareCleanupManager.exe --report C:\temp\report.csv
```
`--report` writes the inventory and safety verdicts to a CSV. `--selftest <out.txt> [paths…]`
prints the protected-folder verdicts and, for every installed app, the leftover footprint and every
item a clean uninstall would find right now (read-only).

## Known limits
- Logged-off users' hives aren't loaded, so their per-user apps don't appear.
- Signature revocation is checked from cache only. This avoids hangs when offline.
- An uninstaller that hands off to a service or scheduled task can exit early. The registry check
  afterwards reports this as "entry still present".
- MSIX: the elevated broker started from inside the package has not been tested on a signed install.
- The leftover scan matches by folder, key and target paths, not by file contents. It does not scan
  `HKCR` (COM/file associations), firewall rules or drivers' INF store. Those are left alone.
- Other users' AppData and HKCU aren't scanned. Only the signed-in user's are.
- When the tool is started from inside another packaged app (MSIX), Windows may redirect that
  app's AppData writes. The tool detects the redirection and keeps those folders rather than
  following it.

## Contact
Questions, bugs or suggestions: projectmakeathome@gmail.com, or open an issue on GitHub.
