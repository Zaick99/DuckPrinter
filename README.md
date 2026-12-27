<div align="center">

<img src="assets/readme/hero.svg" width="100%" alt="DuckPrinter, network and shared printers on hundreds of Windows PCs">

# DuckPrinter: printers on hundreds of Windows PCs

**A free, open source tool that installs, shares and removes printers on remote Windows PCs.**<br>
Paste a list of computers, pick a driver, confirm. It also looks after the printers' MAC accounts in Active Directory.

[![Latest release](https://img.shields.io/github/v/release/Zaick99/DuckPrinter?style=for-the-badge&label=release&color=FFA800&labelColor=1C1C20)](https://github.com/Zaick99/DuckPrinter/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/Zaick99/DuckPrinter/total?style=for-the-badge&label=downloads&color=F4EFE4&labelColor=1C1C20)](https://github.com/Zaick99/DuckPrinter/releases)
[![License](https://img.shields.io/badge/license-MIT-D3242C?style=for-the-badge&labelColor=1C1C20)](LICENSE)

[**Download**](#download) · [Guide](docs/guide.md) · [Changelog](CHANGELOG.md)

<br>

<img src="assets/readme/card-list.svg" width="420" alt="Paste a list, press go: hundreds of PCs straight from Excel, one driver, one confirmation">
<img src="assets/readme/card-wait.svg" width="420" alt="PC off? It waits: tried again every 10 minutes, until it comes back">
<img src="assets/readme/card-share.svg" width="420" alt="Shared printers: one PC has it, the others print on it, and sharing is switched on for you">
<img src="assets/readme/card-path.svg" width="420" alt="Always a second way: WinRM or WMI, one account or the next">
<img src="assets/readme/card-mac.svg" width="420" alt="MAC accounts, sorted: find, create and fix the 802.1X accounts of your printers in Active Directory">
<img src="assets/readme/card-one.svg" width="420" alt="One file, always fresh: it updates itself from GitHub, and goes back if the new version will not start">

<img src="assets/readme/pond.svg" width="100%" alt="">

## One window, every printer

<img src="assets/readme/queue.png" width="828" alt="The task queue of DuckPrinter: 18 PCs, 11 done, 3 running, one refused and one switched off, with a live chart">

<sub><b>Task programmati</b>: eighteen PCs, one glance. Done, running, refused, switched off.</sub>

<br>

<img src="assets/readme/share.png" width="410" alt="Sharing a printer: the printers of PC0001, one chosen, with HP as the name of the share">
<img src="assets/readme/mac-auth.png" width="410" alt="MAC Auth: the Active Directory account of a printer, with its sign-in test passed">

<sub><b>Stampante condivisa</b>: pick it, name it, share it. &nbsp;·&nbsp; <b>MAC Auth</b>: the whole account on one card.</sub>

<img src="assets/readme/pond.svg" width="100%" alt="">

</div>

## Download

| System | File from the [latest release](https://github.com/Zaick99/DuckPrinter/releases/latest) |
|---|---|
| **Windows** 10, 11, 64-bit | `DuckPrinterManager.exe`; portable, about 73 MB, nothing to install |

There is no commercial certificate, so Windows warns on the first run. Check the file against `SHA256SUMS.txt`.
From 2.1.0 on it updates itself.

The interface is in Italian. On the first start open **Impostazioni** (Settings): the domain, the OU and the paths it comes with
are [examples](docs/guide.md#configuration), to replace with yours.

## What it does

- **Install** on a whole list of PCs: driver, port, queue and, where you want it, default printer. Drivers are read from the
  `.inf` the way Windows reads them.
- **Share** a printer attached to one PC and install it on the others, with a simple name such as `\\PC0001\HP`.
- **Remove** by address, by host name, or every network printer at once; also just before installing the new one.
- **Queue** with a task for each PC: now, tonight or tomorrow, with retries, pause, a live chart and a CSV for Excel.
- **Check a PC**: **Controlla PC** looks at name, ports, accounts, spooler and disk, and says in one sentence what to do. It
  changes nothing.
- **MAC accounts** in Active Directory: search in any format, edit in place, create, reset, test the sign-in.

The details of each are in the [guide](docs/guide.md).

## Questions

**Do the PCs need an agent?** No. They need WinRM, or WMI together with the `C$` share, and an account that is a local
administrator. When one way fails, DuckPrinter [tries the next](docs/guide.md#how-it-reaches-the-pcs).

**What if a PC is switched off?** Its task waits, and the PC is tried again every 10 minutes, with no expiry unless you set one.
DuckPrinter must be open for that; the queue is saved, and goes on when you open it again.

**Can it lock my account?** It is built not to: when the domain refuses the password, the tasks stop using that account until you
sign in again. The password you sign in with stays in memory and is never written to disk.

**Is it free?** Yes, under the MIT license, with no account and no telemetry. At start and every 12 hours it asks GitHub for a newer
version, and you can turn that off.

## Building

The .NET 8 SDK and Rust, on Windows.

```powershell
.\build.ps1 -SelfContained
```

The commands for the single portable file are in the [guide](docs/guide.md#building).

## License

[MIT](LICENSE). Brands and product names belong to their owners.

<div align="center">

<sub>Example data and simulated PCs in every picture. The application ran under Wine, with free fonts in place of the Windows ones.</sub>

<br><br>

<a href="https://github.com/Zaick99/DuckPrinter"><img src="assets/readme/finale.svg" width="100%" alt="Take the duck home. If it saved you a walk to every desk, leave it a star."></a>

</div>
