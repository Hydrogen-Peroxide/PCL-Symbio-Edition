# PCL Symbio Edition Privacy Policy

**Effective date: 2026-12-30**

**Applies to: PCL Symbio Edition 2.18.2-hotfix.2 and later versions**

PCL Symbio Edition ("PCL SE", "we", "us") is an open-source third-party Minecraft launcher maintained by Hydrogen-Peroxide, built on the open-source PCL CE codebase. This policy explains how the PCL SE launcher itself collects, uses, stores and protects your information. It does not apply to the official PCL, PCL CE, the Minecraft game itself, or any third-party website or service.

We follow data minimisation: **telemetry is off by default** and is enabled only if you choose to; PCL SE requires no account registration, contains no advertising, and does not sell your personal information to advertisers.

## 1. Information we process

PCL SE collects only limited information in the following two categories of **anonymous telemetry**. The two categories are independent and both are off by default.

| Type | Default | What is collected | Purpose |
|---|---|---|---|
| Crash and error diagnostics | Off | Exception type, names of exception types in the chain, a redacted PCLSE stack fingerprint (method names from PCLSE code only, up to 12 frames), launcher version and version code, update channel, interface type (new/classic), error source and a redacted page identifier | Diagnose crashes and defects, improve stability |
| Launcher usage statistics | Off | A session ID randomly generated for each run (not persisted across launches), Windows OS build number, CPU architecture, physical memory tier (≤8 / 9–16 / 17–32 / >32 GB), interface type, startup events, Java and Bedrock launch results (edition, normalised loader category, success or failure, duration bucket), performance buckets (bucketed FPS, average frame time, maximum frame time and count of long frames) | Understand feature usage and performance, improve the experience |

Notes:

- Telemetry is sent through the [Sentry](https://sentry.io) .NET SDK. The SDK disables default PII sending (`SendDefaultPii=false`), automatic session tracking, user information collection, cookies and URL query parameters.
- Before a crash diagnostic is sent, contexts that the SDK attaches automatically — user identifiers, server name, timezone, OS name and version, device name, threads and memory details — are removed. Exception messages are reduced to sanitised text, absolute paths are replaced with `[path]`, and sensitive fields such as `access_token`, `refresh_token`, `uuid` and `serverip` are replaced with `[redacted]`.
- **Never sent**: log contents, player names, accounts, UUIDs, server addresses, file paths, chat messages, device names or system usernames. We also do not collect other launchers' installations, network topology or hardware fingerprints.
- Performance tracing transactions are sampled at 5%; their fields are still the same bucket ranges described above.

## 2. Consent, controls and local data management

- After you accept the user agreement on first launch, if this build has a PCL SE-owned telemetry endpoint configured, the launcher shows a dialog letting you **separately** choose "Crash and error diagnostics" and "Launcher usage statistics". Both are unchecked by default; choosing "Keep both off" stops further prompts.
- Your choice is stored in the local configuration and shared by the new and classic interfaces.
- You can turn either option on or off at any time under Settings → Anonymous telemetry. Turning both off stops the reporting SDK immediately and no reporting channel is created; when only one option is on, only events belonging to that option are sent and the other category is filtered out. Declining or withdrawing consent does not affect any other launcher functionality.
- Usage events are first written to the local queue `%LOCALAPPDATA%\PCLSE\pclse-telemetry-v1.jsonl` (up to 200 entries). You can open the local telemetry queue from Settings or delete it with "Delete local telemetry data". Deleting the local queue does not recall events already sent to Sentry.
- If the current build has no PCL SE-owned telemetry endpoint configured, the settings page says that no data will be uploaded. PCL SE never reuses PCL CE's telemetry endpoint.

## 3. Recipient, international transfer and retention

- Telemetry is received by the crash and performance monitoring service **Sentry** (Functional Software, Inc.). Data is sent via the Sentry SDK to a PCL SE project-specific endpoint; it is currently located in Sentry's US region, so enabling telemetry involves transferring the relevant data abroad.
- Due to the nature of internet communication, Sentry receives your IP address and may infer your approximate geographic region from it. Apart from the IP address, telemetry events contain no information that directly identifies you.
- Sentry processes data under its own privacy policy: [Sentry Privacy Policy](https://sentry.io/privacy/).
- Telemetry is used only for crash diagnosis, stability and performance statistics and product improvement; it is not used for advertising or profiling, and is not sold or shared with third parties.
- Telemetry events in Sentry are retained according to the Sentry project's retention settings and deleted automatically when they expire. We do not build profiles linked to specific individuals from telemetry; because telemetry contains no account identifiers, we generally cannot associate an event with a particular user.
- Except where required by law, we do not provide telemetry data to anyone other than Sentry.

## 4. Third-party services (used at your request)

PCL SE connects to third-party services to provide features you request. Those services receive the information necessary to fulfil the request — typically your IP address, request time, User-Agent and requested resource paths; search terms when searching; tokens issued by Microsoft, Xbox or Mojang when signing in. Their handling is governed by their own privacy policies, which we do not control. Main services include:

- **Microsoft account, Xbox Live and Minecraft online services**: sign-in uses the Microsoft OAuth device code flow; you enter your credentials on Microsoft pages (such as `login.microsoftonline.com` and `login.live.com`), and PCL SE never sees or stores your password. Access and refresh tokens are stored encrypted at rest with the Windows Data Protection API (DPAPI). Xbox gamertag, XUID, avatar URL and cache are used for account display and switching. Ownership checks and joining servers send the necessary tokens and profile data to Mojang authentication and session services.
- **Mojang / Minecraft resource services**: version manifests, assets, libraries and skin data (e.g. `piston-meta.mojang.com`, `launchermeta.mojang.com`, `libraries.minecraft.net`, `resources.download.minecraft.net`).
- **Mod and modpack platforms**: CurseForge (`api.curseforge.com`) and Modrinth (`api.modrinth.com`) and their CDNs; searches, browsing and downloads send query terms or resource IDs.
- **Java runtime download sources**: Adoptium / Eclipse Temurin, foojay, BellSoft Liberica, Amazon Corretto, Oracle OpenJDK, GraalVM Community and others; contacted only when you download a runtime from Settings → Java.
- **Java version and loader installation sources**: metadata services and mirrors provided by Forge, NeoForge, Fabric, Legacy Fabric, Quilt, OptiFine, LiteLoader, Cleanroom, LabyMod, authlib-injector and similar projects.
- **Bedrock services**: the mcappx.com version catalog, Xbox download nodes, GitHub (lip, LeviLamina and others), and download addresses declared inside modpacks.
- **Update checks, announcements and custom homepages**: GitHub API, CNB, the project website and announcement feeds, and addresses configured in custom homepages.
- **Mirrors and acceleration services**: such as BMCLAPI, ghproxy, gh-proxy and jsDelivr, used only to speed up resource or metadata downloads.
- **Skin sites you add yourself or external links inside modpacks**: data produced by visiting them is handled by those sites under their own privacy policies.
- **Local Yggdrasil skin server**: when applying local skins to offline profiles, PCL SE starts a temporary HTTP server bound only to `127.0.0.1` with a one-time random path prefix. It is not exposed to the network and does not upload your skins.

## 5. Information stored locally

Most PCL SE data stays on your computer:

- The `PCL\` folder in the launcher directory: configuration files, logs (`PCL\Log\Launch-*.log`), caches and the local skin library. Logs may contain file paths, player names, server addresses and error stacks; they are stored locally only and **are not uploaded automatically**. Please review and redact sensitive details before sharing logs with others or in a report.
- `%APPDATA%\PCLSE` and `%LOCALAPPDATA%\PCLSE`: shared and local configuration, encrypted account credentials, avatar caches and the local telemetry queue.
- Installed games, mods, modpacks, saves and screenshots stay local; PCL SE does not upload them unless you send them yourself, for example by exporting, sharing or attaching them to a report.
- You can delete these files or folders at any time to remove local data; back up your saves first. PCL SE has no cloud sync and no cloud account.

## 6. How we protect information

- Account tokens are encrypted at rest with the Windows Data Protection API (DPAPI); plaintext passwords are never stored.
- Default PII collection is disabled in the telemetry SDK; events are filtered by consent and exception messages and contexts are redacted; log contents are never forwarded automatically.
- The source code is open on GitHub, so you can review these implementations directly.
- No internet transmission is absolutely secure. Keep your device and Microsoft account credentials safe and do not disclose verification codes or tokens publicly.

## 7. Your rights

Under applicable law, including the Personal Information Protection Law of the People's Republic of China, you may:

- **Be informed** about our processing through this policy and the open-source code;
- **Decide and withdraw consent** by choosing "Keep both off" on first launch, or by turning each option on or off under Settings → Anonymous telemetry at any time;
- **Delete** the local telemetry queue, local configuration/data folders, or saved accounts from account management;
- **Access and correct** data through launcher settings or by editing local configuration files;
- **Ask questions or raise concerns** through the contact details below.

For anonymous telemetry events already sent to Sentry, we generally cannot link them to a specific person because they contain no account identifiers; we will respond to specific requests within the scope of applicable law.

## 8. Protection of minors

PCL SE is a general-purpose tool for Minecraft players and is not specifically directed at minors. If you are under 14, please use the launcher with the consent and guidance of a guardian. Telemetry is off by default and contains no account-identifying information; if a guardian finds that a minor enabled telemetry, turn it off under Settings → Anonymous telemetry and delete the local telemetry data.

## 9. Changes to this policy

This policy may be updated as features change. Updated versions will be published in this repository with a new effective date; for significant changes we will mention them in release notes or the README. Where applicable law requires new consent, we will ask for it separately.

## 10. Contact us

- Repository and issues: <https://github.com/Hydrogen-Peroxide/PCL-Symbio-Edition/issues>
- Project website: <https://hydrogen-peroxide.github.io/PCL-Symbio-Site/>
- Source repository: <https://github.com/Hydrogen-Peroxide/PCL-Symbio-Edition>

Please do not paste account credentials, verification codes, or full logs containing personal paths or server addresses into public issues; redact them first.

---

The Simplified Chinese version of this policy is authoritative. Translations are provided for convenience only; in case of ambiguity, the Simplified Chinese version prevails.
