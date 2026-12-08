# 🌐 SupportToolKit — Enterprise Network Discovery, CCTV Radar & IT Operations Suite

> **Full-Stack Windows Desktop Application + Cloud Licensing Backend + Telegram Control Plane**  
> Built with **.NET 10**, **C#**, **WPF (MVVM)**, **ASP.NET Core Minimal APIs**, **PostgreSQL (Supabase)**, and **SQLite**.

---

## 🎯 Project Overview

**SupportToolKit** (`NetworkDiscoveryTool`) is an enterprise-grade workstation and cloud licensing ecosystem engineered for **Network Engineers**, **CCTV / Surveillance Specialists**, and **IT Operations Teams**.

It combines **high-speed asynchronous network discovery**, **zero-config cross-subnet IP camera radar**, **interactive live topology mapping**, **Windows/IIS/SQL diagnostic tools**, and a **hardware-bound cloud licensing & auto-update platform** into a single cohesive solution.

---

## 🏛️ System Architecture

```mermaid
flowchart LR
    subgraph Client["🖥️ Windows Desktop Client (WPF .NET 10)"]
        UI["19 MVVM Views & Dashboards"]
        NET["Network & Camera Radar\n(ONVIF, SADP, Dahua, i-PRO, ARH, ARP)"]
        OPS["IT Ops Toolkit\n(IIS, Windows Services, Process, SQL, Logs)"]
        SEC["Local Security & Offline Cache\n(DPAPI, PBKDF2, HWID, SQLite)"]
    end

    subgraph Server["☁️ Cloud Licensing & Update Server (ASP.NET Core)"]
        API["Minimal APIs\n(/api/auth, /api/user, /api/admin, /api/app)"]
        AUTH["HMAC-SHA256 Bearer Auth\n& PBKDF2-SHA256"]
        DASH["Web Admin Hub\n(index.html)"]
        BOT["Telegram Polling Worker\n(AdminChatId Verified)"]
    end

    subgraph Data["🗄️ Persistence & External"]
        PG[("Supabase PostgreSQL\n(Production)")]
        SQLITE[("SQLite\n(Local / Fallback)")]
        TG["Telegram Bot API"]
    end

    UI <--> NET
    UI <--> OPS
    UI <--> SEC
    Client <-->|"HTTPS + Bearer JWT"| API
    DASH <-->|"Bearer JWT"| API
    API --> AUTH
    API <--> PG
    API <--> SQLITE
    BOT <-->|"Long Polling + Strict Peer Auth"| TG
    BOT <--> PG
```

---

## 🧩 Solution Modules (7 Projects)

| Project | Role & Responsibility |
| :--- | :--- |
| **`NetworkDiscoveryTool.Core`** | Domain entities (`User`, `Device`, `DiscoveredCamera`, `Scan`, `Port`, `OperationLog`, `AppSetting`) and service contracts (`INetworkScanner`, `ICameraDiscoveryService`, `IDeviceClassifier`). |
| **`NetworkDiscoveryTool.Helpers`** | Low-level network utilities: Win32 `iphlpapi.dll` `SendARP` / `GetIpNetTable` MAC resolution, NetBIOS/mDNS/DNS/HTTP hostname resolution, and CCTV/Network OUI vendor database. |
| **`NetworkDiscoveryTool.Data`** | Entity Framework Core (`AppDbContext`) managing local SQLite persistence, scan history, devices, and settings. |
| **`NetworkDiscoveryTool.Services`** | Core engines: Multi-range async network scanner, cross-subnet camera radar, hardware ID fingerprinting (WMI), DPAPI offline licensing, cloud auth client, SHA-256 verified auto-updater, and PBKDF2 password hasher. |
| **`NetworkDiscoveryTool.UI`** | Modern WPF desktop workstation with 19 feature views, dynamic theme switching (Dark / Light / Deep Blue), Serilog file logging, and elevated Windows/IIS/SQL administration modules. |
| **`NetworkDiscoveryTool.Server`** | Standalone ASP.NET Core Web API backend, Web Admin Dashboard (`wwwroot/index.html`), Supabase PostgreSQL / SQLite storage, HMAC-SHA256 Bearer token service, and Telegram Bot background polling service. |
| **`NetworkDiscoveryTool.ConfigTool`** | Admin CLI utility (`TelegramConfigTool`) for generating AES-256 encrypted configuration blobs (`telegram.enc`). |

---

## 🚀 Core Features & Capabilities

### 1. 📹 Zero-Config Cross-Subnet Camera Radar
- **Multi-Protocol Discovery:** Simultaneously runs dedicated UDP multicast/broadcast listeners and Layer-2 probes for:
  - **Hikvision SADP** (`239.255.255.250:37020`)
  - **Dahua Discovery** (`239.255.255.251:37810` / `37811` / `38888`)
  - **ONVIF WS-Discovery** (`239.255.255.250:3702`)
  - **Panasonic / i-PRO EasyIP & SSDP** (`10669` / `10670` / `1900`)
  - **ARH / Carmen LPR & Traffic Radars** (`5000` / `5001`)
  - **Win32 `SendARP` & ARP Cache OUI Lookup**
- **Cross-Subnet Detection & One-Click Match IP:** Detects cameras sitting on different IP subnets (`Subnet Mismatch`) and lets engineers add a non-conflicting secondary IP to their NIC (`netsh`) in one click (`⚡ Match IP`), plus instant **Web UI** and **RTSP** stream links.
- **Self-Echo & VPN Filtering:** Automatically excludes local host NICs, MACs, and virtual VPN adapters (e.g., Tailscale/WireGuard) from false positives.

### 2. 🔍 High-Speed Async Network Scanner & Auto-Classifier
- **Flexible Targeting:** Supports single IPs, dash ranges, multiple comma-separated subnets, and CIDR blocks (`/16`–`/32`).
- **Deep Fingerprinting:** Combines ICMP Ping, concurrent TCP port probing (18+ enterprise ports), NetBIOS UDP `137`, DNS/mDNS (`DnsClient`), and HTTP/HTTPS banner & `<title>` grabbing.
- **Intelligent Device Classification:** Categorizes assets into **Routers, Switches, Servers, Workstations, IP Cameras, Printers, and Access Controllers** using MAC OUI prefixes and port/banner heuristics.

### 3. 🗺️ Live Interactive Network Topology Map
- **Hierarchical Visualization:** Renders core gateways, distribution switches, and grouped endpoints dynamically.
- **Deep Inspection Drawer:** Click any node for MAC, vendor, OS, open ports, latency, and quick actions (Ping, Tracert, SSH, RDP, HTTP/HTTPS).
- **Multi-Format Export:** Export high-resolution **PNG** topology snapshots, structured **JSON** graphs, **CSV** inventories, and formatted **Excel (`.xlsx`)** workbooks.

### 4. 🛠️ Integrated IT Operations Diagnostic Suite (19 UI Views)
- **Dashboard & Universal Search:** Live KPI cards, OS/platform distribution charts (`LiveChartsCore`), hardware diagnostics (CPU, RAM, Disk, Windows Services, IIS, SQL Server status), and global instant search.
- **IIS Web Server Monitor:** Inspect sites, bindings, and Application Pools (`Microsoft.Web.Administration`), and perform Start / Stop / Recycle / `iisreset` actions (Admin-gated).
- **Windows Services Controller:** Enumerate, search, and control local services (`ServiceController` + WMI).
- **Process & Startup Manager:** Monitor running processes, resource usage, startup registry entries (`Run` keys), and manage process lifecycles/priorities.
- **SQL Server Diagnostic Tester:** Test Windows/SQL Server connections (`Microsoft.Data.SqlClient`), run built-in DMV health/latency queries, and store DPAPI-encrypted connection profiles.
- **Ping Monitor & Port Checker:** Real-time ICMP latency graphing, packet loss tracking, custom TCP range scanning, and banner grabbing.
- **Log Collector & Event Auditor:** Collect Windows `Application`, `System`, and `Security` Event Logs plus IIS/custom log folders into timestamped ZIP archives.
- **Scan History, Comparison & Operation Audit:** Compare two historical network scans to detect added/removed/changed hosts, and audit user operations with role-scoped visibility.

### 5. ☁️ Cloud Licensing, Family Seats & Remote Admin Control Plane
- **Hardware-Bound Anti-Abuse Licensing:** Generates a SHA-256 Motherboard/BIOS/CPU/Disk fingerprint (`HardwareIdService` via WMI) enforcing **1 Trial per physical PC** and up to **3 active devices** for subscribed accounts.
- **Family / Team Sub-Accounts:** Subscribed primary users can create and manage up to **2 team sub-accounts** sharing their subscription validity and 3-device pool.
- **Offline Registration & Auto-Sync:** Allows 30-day offline onboarding and automatically synchronizes with the cloud server once connectivity is restored.
- **Web Admin Hub (`wwwroot/index.html`):** Real-time KPI dashboard for managing accounts, subscriptions, trials, device bindings, family seats, and app releases.
- **Telegram Bot Admin Integration:** Real-time registration/subscription alerts and remote admin actions (`/approve`, `/reject`, inline callbacks for approvals, extensions, and device blocking).
- **Verified Auto-Updater:** Checks `/api/app/check-update`, validates HTTPS/origin, enforces **SHA-256 checksum (`FixedTimeEquals`)** and PE executable (`MZ`) verification before applying updates.

---

## 🛡️ Security Architecture & Hardening

- **Authentication & Authorization:**
  - **PBKDF2-SHA256** (`100,000` iterations, 16-byte random salt, `CryptographicOperations.FixedTimeEquals`) on both Server and Desktop, with automatic transparent upgrade from legacy hashes.
  - **HMAC-SHA256 Bearer Tokens** (`AuthTokenService`) protecting all `/api/admin/*` and `/api/user/*` endpoints, with server-side DB role/suspension re-verification on every request.
  - **Strict Telegram Peer Verification:** Background polling service verifies both `from.id` and `chat.id` against `AdminChatId` before executing any callback or chat command, with HTML entity encoding (`WebUtility.HtmlEncode`) on all outbound alerts.
- **Web & Transport Security:**
  - HTTPS transport (`https://supporttoolkit.runasp.net`), restricted CORS policy, `AllowedHosts` allowlisting, and delegated DOM event handling in the Web Admin Dashboard eliminating inline XSS vectors.
- **Desktop & Supply-Chain Hardening:**
  - Zero hardcoded bot tokens, DB passwords, or default admin credentials inside distributed client binaries.
  - Strict input/IP validation (`IPAddress.TryParse`, strict hostname regex, URI scheme checks) before `cmd.exe`, `mstsc.exe`, `netsh`, and `ShellExecute` invocations.
  - Role-based UI & ViewModel command guards (`IsAdmin`) across history, user management, IIS, Windows Services, and database reset actions.

---

## 🧰 Complete Technology Stack

| Layer | Technologies & Libraries |
| :--- | :--- |
| **Runtime & Language** | `.NET 10.0` (`net10.0` / `net10.0-windows`), `C#` (`Nullable` + `ImplicitUsings`) |
| **Desktop UI** | `WPF` (`UseWPF`, `UseWindowsForms`), `CommunityToolkit.Mvvm` `8.4.0`, `MaterialDesignThemes` `5.2.1`, `MaterialDesignColors` `5.2.1`, `FontAwesome.Sharp` `6.6.0`, `LiveChartsCore.SkiaSharpView.WPF` `2.0.0-rc3.3` |
| **Backend & Web** | `ASP.NET Core Minimal APIs` (`.NET 10`), Vanilla HTML5 / CSS3 / ES6 Admin SPA |
| **Databases & ORM** | `Entity Framework Core` (`Microsoft.EntityFrameworkCore.Sqlite` `10.0.0-preview.3`, `Npgsql.EntityFrameworkCore.PostgreSQL` `10.0.3`, `SQLitePCLRaw.lib.e_sqlite3` `2.1.13`), `Supabase PostgreSQL`, `Microsoft.Data.SqlClient` `6.0.1` |
| **Networking & System** | `DnsClient` `1.8.0`, `System.Management` `9.0.0` (WMI), `System.ServiceProcess.ServiceController` `9.0.0`, `Microsoft.Web.Administration` `11.1.0` (IIS), Win32 P/Invoke (`iphlpapi.dll`, `user32.dll`, `shell32.dll`, `advapi32.dll`) |
| **Security & Crypto** | `System.Security.Cryptography.ProtectedData` `9.0.0` (Windows DPAPI), `PBKDF2-SHA256`, `HMAC-SHA256`, `AES-256-CBC` |
| **Logging & Export** | `Serilog` `4.2.0` + `Serilog.Sinks.File` `6.0.0`, `ClosedXML` `0.104.2` (`.xlsx`), `System.IO.Compression` (`.zip`) |
| **Packaging & Installers** | `dotnet publish` (Self-Contained Single-File `win-x64` & Framework-Dependent IIS), PowerShell (`publish.ps1`), Batch Installer, Inno Setup (`SupportToolKit_InnoSetup.iss`) |
