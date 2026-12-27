# Duck Printer Manager Changelog

Format: [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [2.2.0] - 2026-12-27

### Added

- **Shared printers.** A third choice in the wizard, **Stampante condivisa**: name the
  PC the printer is attached to, read its printers, pick one. If it is not shared yet,
  **Condividi e continua** turns sharing on; then the wizard goes on as usual with
  computers, driver, name and default printer.
- **Simple share names**: the application suggests the brand (`HP`, `Canon`, `Kyocera`),
  with a number only when that name is already taken on the PC (`HP2`). You can change
  it. A printer that is already shared keeps its name.
- **Suffisso**: a field of its own for the text added after the printer's name, such as
  `(PR0042)`, for network and shared printers alike. `{PC}` stands for the PC that
  shares the printer.
- **Shared printers can be removed** by path (`\\PC0001\HP`), or by PC name to remove
  every printer that PC shares.

### Changed

- **Togli TUTTE le stampanti di rete** also removes printers connected to a share
  through a local port. Until 2.1.0 they were left in place.

## [2.1.0] - 2026-12-26

### Added

- **The application updates itself.** At start and every 12 hours it asks GitHub for the
  latest release; when there is one, **Aggiorna alla x.y.z** appears next to the version
  number: download, SHA-256 check, a trial start of the new executable, swap, restart.
  The queue and the settings stay as they were. If the new version does not start, the
  previous one is put back and that version is no longer installed on its own. In
  **Impostazioni › Task e sistema › Aggiornamenti e avvio** the check can be turned off,
  or the new version can be downloaded on its own and installed when you close the
  application.
- **Controlla PC**: from a task, or from its log window, see why a PC does not work — name,
  ping, ports, which account gets in and how, spooler, disk space, pending reboot, and the
  printers already installed — with one sentence saying what to do. Nothing is changed on
  the PC.
- **The AD account is protected from lockout.** If its password is changed or rejected while
  the queue runs, one check against the domain controller decides, with the other tasks
  waiting: the tasks stop using it and the application asks you to sign in again, instead of
  trying the wrong password on every PC.
- **The account that worked on a PC is remembered** and tried first the next time. Only the
  kind of account is saved, never names or passwords.
- **Esporta**: the selected tasks, or those the filter shows, as a CSV for Excel.
- **Start with Windows**, minimised, for the current user.
- **Progress on the taskbar icon**, and a notice when the queue is finished.
- **Reimposta password** in MAC Auth: sets the account's password back to its MAC when
  the sign-in test says they differ.
- **A waiting task says what it is waiting for**: *dopo <task>*, when an earlier task
  for the same PC is paused or failed.
- **A warning for driver folders over 500 MB**, usually a sign that the wrong folder was
  picked.

### Changed

- **The temporary password for new accounts is random, and different for each one**, unless
  you set your own. Until 2.0.3 the default was a fixed password written in the source code;
  if you never changed it, it is replaced automatically. It is only used for the moment
  between creating the account and setting the MAC as its password.
- **Accounts outside the printers' OU are read-only.** Search still finds them, marked
  **Fuori dalla OU stampanti**; editing, deleting and resetting the password are
  refused, in the page and in the script.
- **A driver already on the PC is not sent again** over WinRM.
- **Each task works in its own folder on the PC**, `C:\Windows\Temp\DuckPM-<random>`,
  created with access for SYSTEM and administrators only.

### Fixed

- **Closing the application took about 8 seconds and skipped the last save of the queue**: the
  shutdown was waiting for itself.
- **Some log lines were written twice** to the log file.
- **A rejected password is reported as such**, no longer as a missing administrator right.
- **A stale DNS record could send a task to the wrong PC.** The PC's own name is checked
  first; if it differs, the task stops without changing anything.
- **Removing by IP address no longer widens to other addresses** that share a DNS name
  with it.
- **Unreadable settings or queue files are no longer lost**: they are kept as `.bad`,
  the application says so, and the scheduler starts paused when the settings could not
  be read.
- **"Duplicates" could drop a task that was needed**, such as the second install in
  install, remove, install. Only consecutive identical tasks count now.
- **PowerShell processes left running** if the application was killed: they now close
  with it.
- **A new account whose MAC password could not be set** is reported as such, instead of
  looking complete.

## [2.0.3] - 2026-11-13

### Fixed

- **Signed drivers that would not install on some PCs (HP Universal Printing, for one).**
  `pnputil` stopped with `0xE0000242`: the publisher that signed the driver's catalogue was
  not yet trusted on that PC. Installing by hand, Windows asks *"Always trust software from
  HP?"*; over WinRM nobody can answer, so the install failed silently ("0 packages added",
  `printui` exiting with 0 and installing nothing). Before installing, the app now adds the
  signer of each catalogue to the PC's **Trusted Publishers** — only for valid signatures
  that chain to a trusted root, which is what clicking *Install* does. On by default;
  **Impostazioni › Deploy › Rendi attendibile l'editore dei driver firmati** turns it off.
- **The `pnputil` exit codes are translated in the task log** (publisher not trusted, root
  not trusted, unsigned driver, catalogue not matching the files, reboot required).
- **"Temporary folder not removed" no longer appears for an account that was refused**:
  with *access denied* the folder was never created, so there is nothing to remove.

## [2.0.2] - 2026-11-09

### Added

- **Automatic migration from 2.0.0.** On first start the files in
  `%LOCALAPPDATA%\Duck\PrinterManager` (settings, task queue, log, driver cache) are
  moved to `%APPDATA%\duck\DuckPrinter`, and the driver-cache paths inside queued tasks
  are rewritten, so those tasks still find their drivers. It works even if 2.0.1 has
  already been started: the empty queue 2.0.1 created is replaced by the old one. The
  theme keeps the choice made before.

### Fixed

- **Drivers with many files (Canon's, for one) failing while being copied.** A driver now
  travels as a single zip, packed by the app in `%APPDATA%\duck\DuckPrinter\tmp` and
  deleted when the attempt ends, and is unpacked on the PC into a short, accessible
  temporary folder, `C:\Windows\Temp\DuckPM\<8 characters>`, instead of
  `C:\ProgramData\DuckPM\job_<task>_<...>\drv`. No more paths over 260 characters under
  Windows PowerShell 5.1, no read-only files, a single transfer over WinRM too. When a file
  cannot be unpacked, the error names it and says how long its path is.
- **The temporary folder is always removed** when the operation ends, whether it
  succeeded or not: attributes cleared, repeated attempts, `rd /s /q` as a last resort.
  Folders left by interrupted attempts are removed after a day, and only the ones the app
  created.
- Installations still using the old default working folder switch to the new one on their
  own.
- **The task list in Scheduled tasks** now fills its panel to the bottom. A fixed 64 px
  space for the selection bar was always reserved, even with nothing selected; now it
  appears only while the bar is shown.

## [2.0.1] - 2026-10-23

### Changed

- **Dati nella suite Duck.** Config, task, log, cache dei driver e tema ora sotto
  `%APPDATA%\duck\DuckPrinter` (prima config in `%LOCALAPPDATA%\Duck\PrinterManager`
  e tema in `%APPDATA%\Duck\theme`). Nessuna migrazione automatica: i file della
  2.0.0 restano dove sono finché non li sposti a mano.

## [2.0.0] - 2026-10-20

The first release of version 2: the PowerShell script `start.ps1` rewritten as a
.NET 8 application, with PowerShell kept for the commands on the PCs and a Rust
core for the task queue and everything held in memory.

### Added

- **Deploy as a wizard.** Operation, computers, driver, printer, summary, done —
  one decision per step. Two lists of PCs when installing (with and without the
  default printer, `*` in a pasted list picks the first); one list when removing.
- **Drivers read with SetupAPI**, the same engine Windows uses, with the old text
  parser as a fallback. Single `.inf` files or whole driver folders, drag and drop.
- **Remove before install**, asked in the summary: the printer on the same port,
  another address, or every network printer.
- **Starting values for the wizard** in **Impostazioni → Procedura**, for installs
  and for removals, so a deploy repeated every week is a list and a confirmation.
- **A task per PC, in order.** Tasks for the same PC run in the order they were
  created; a PC that is off is pinged again every 10 minutes, with no expiry and no
  limit on attempts.
- **Two accounts, tried in turn.** The AD account you signed in with and your
  Windows account; the next is used only on *access denied*. When both are denied
  the task says the account must be a local administrator, and signing in to AD
  retries those tasks at once.
- **Scheduled tasks** with live counters, a completion chart updated in real time,
  a log window per task, pause/resume, edit, and clean-up of duplicates.
- **MAC Auth**: search by MAC or host name (with DNS and ARP for names not in AD),
  the whole account on one card, automatic sign-in test, edit in place (a new MAC
  is also the new password), a wizard for new accounts, and deletion from the card.
- **Light and dark theme** without a flash on switching, an optional glass window
  with Windows' blur, illustrations in the sidebar, and a duck avatar dressed
  according to the first letter of the user's name.

### Changed

- The configuration file keeps the keys of version 1: an old `duck_config.json`
  next to the executable is imported on first start.
- The defaults in the code are example values (`example.local`, `OU=Printers,...`);
  the real ones are set in **Impostazioni**.

[2.0.0]: https://github.com/Zaick99/DuckPrinterManager/releases/tag/v2.0.0
