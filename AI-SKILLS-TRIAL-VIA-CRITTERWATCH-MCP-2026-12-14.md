# AI Skills trial access through CritterWatch MCP: research note

2026-12-14. Research only: no code changed, no issues filed, nobody contacted. This builds on
`AI-SKILLS-MCP-DISTRIBUTION-RESEARCH-2026-12-10.md` and doesn't repeat it.

Sources read:
- **CritterWatch.** `~/code/CritterWatch` at `origin/main` 8b9cb745d (12/13), read with `git show`. The local checkout is 54 commits behind, and I didn't pull.
- **Portal.** `JasperFx/jasperfx-portal` at the remote `marten` head d521032 (tag v1.2.0), read through `gh api`. The local `~/code/jasperfx-portal` is 8 commits behind.
- **License generator.** `~/code/licensor` (last commit March 2024).
- **Skills.** `~/code/ai-skills` at 423c0b7. There are now 141 skills, and the package is `JasperFx.AiSkills` 1.19.0.
- **The talentos.so post.**

## 1. Bottom line

**Recommendation: one JasperFx-hosted guidance endpoint, gated online by the CritterWatch license key, with two front doors.**
1. A remote MCP endpoint that any agent can connect to directly with the license key as a bearer header.
2. `GuidanceTools` in `CritterWatch.Mcp`, which proxy to the same endpoint.

The skill content never ships in a package. Expiry and revocation are decided on the server against the portal's `Entitlement`.

**It can't credibly ship inside today's package releases, and it doesn't need to.** The content and the gate live server-side, so the endpoint is a deploy, decoupled from the release trains. The only package change is the CritterWatch proxy. That can go in the next CritterWatch patch, once the endpoint is live.

**Effort.** About 4 to 5 dev-days for the endpoint, plus about 1 day for the CritterWatch proxy, so it is realistic this week.

**What changes the framing: paid CritterWatch already includes the AI Skills.** In the portal seed catalogue (`appsettings.json:111-135`), `critterwatch-professional` ($4,000) and `critterwatch-enterprise` ($7,500) both carry `bundledSkuIds: ["ai-skills-bundled"]`. One checkout yields a CritterWatch license *and* an AI Skills registry token. Only `critterwatch-trial` (`:137-149`) leaves the skills out.

So "a CritterWatch trial gates the AI Skills" doesn't add a new product rule. It closes the one gap where a trial doesn't show what the paid plan includes. The trial-to-paid flow is already in the catalogue. Either buy CritterWatch Professional or Enterprise, which include the skills, or buy `ai-skills-solo`/`-team` ($250 to $2,000).

These are seed values. Production SKUs may have been edited through `/admin/products`, so confirm there.

**Why not the fast options:**
- **Embedding the content in `CritterWatch.Mcp` (option a).** The package is published to **public nuget.org** (`.github/workflows/publish-nuget.yml:237-241`). Embedding publishes the library to everyone, behind a check that runs on the client and can be patched out.
- **Bundling an AI Skills registry token into the trial (option e).** This hands every trial user a permanent copy of the whole package. Both options turn the trial into the free substitute the brief wants to avoid.

## 2. What the talentos.so post recommends

The post is "Best ways to share AI skills with your team in 2026" by TalentOS, published 11/12/2026 and updated 12/10/2026. It is vendor content: TalentOS is one of the five options it compares, and it calls itself "a fit comparison, not a hands-on benchmark". The page loaded fine.

It is written for sharing **internal** skills inside one team. Licensing, expiry and usage telemetry barely appear. Agentman's Business tier "activity visibility" is the only telemetry it mentions.

| Approach in the post | How it works | Fit for a paid, license-gated trial |
|---|---|---|
| **Git repo + the `skills` CLI** (vercel-labs/skills, skills.sh) | Installs SKILL.md folders from a git repo into each agent's skills directory; `npx skills update` | **No.** Access is repo-wide read, there is no per-skill gating, and the files are copied to disk with no expiry. It is the open-source twin of what JasperFx already does with `JasperFx.AiSkills` + agentskills-cli, which is right for *buyers* and wrong for a trial. |
| **Claude Code plugin marketplace** | A plugin bundles skills, hooks and MCP servers; a private marketplace with admin-enforced installs | **No, as the carrier of the content.** Plugin skills are copied into the local plugin cache, and it works in Claude Code only. **Yes, as an installer.** A plugin that holds only a small router skill plus a remote MCP server entry can prompt for the license key through `userConfig` with `"sensitive": true`, store it in Claude Code's credential store, and pass it in `headers` as `${user_config.license_key}` ([plugin reference](https://code.claude.com/docs/en/plugins-reference)). That gives one-command setup for Claude Code users, with the content still server-side. |
| **Notion Skills** | Skills as pages in a Notion database, enabled per person over Notion's MCP, at most 30 | **Not applicable.** The content would live in the customer's workspace. |
| **Agentman** | A hosted team library reached through **one MCP connection**, with per-member sign-in, versioning, per-skill access control and activity visibility (Business tier) | **The right pattern, the wrong host.** It is architecturally what the 12/10 note recommends and this note keeps: hosted content, an authenticated MCP endpoint, usage visible to the owner. It validates the approach. Running proprietary content through a third party on per-seat pricing doesn't fit a vendor selling to many customers. |
| **TalentOS** | A hosted workspace; `npx talentos@1 init` installs shared skills into local agent folders; agents can fetch the current version | **Partly.** The fetch-the-current-version half matches the recommendation; the init-copies-to-disk half is a leak. |

**Takeaway.** Of the post's approaches, only **hosted content behind an authenticated MCP connection** can enforce a trial: per-user identity, server-side expiry, usage visibility. Everything that installs files (git, CLI, plugin skills, `init`) is a distribution channel for people who have already paid. One idea is worth taking: a **Claude Code plugin as the installer** for the MCP connection and the router skill (§3, option d2).

## 3. MVP options for a trial via CritterWatch MCP

### (a) Skill content embedded in `CritterWatch.Mcp`, gated offline by the existing trial license

- **Effort.** About 1 to 1.5 days: embed `skills/**` as resources, add 3 tools, check the plan.
- **Leak risk: very high, and wider than the brief assumes.** `CritterWatch.Mcp` is on public nuget.org (`CritterWatch.Mcp.csproj` `PackageId`, `publish-nuget.yml:237-241`). Anyone can `dotnet add package` it and unzip the library without any license. The gate is a client-side `if`. Every future version ships the latest content. For a trial this matters a lot. It isn't "trial users get a copy". It is "the internet gets a copy".
- **Expiry enforcement: broken as written.**
  - `McpLicenseGuard.IsAllowed()` caches its answer for the life of the process (`src/CritterWatch.Mcp/Licensing/McpLicenseGuard.cs:9,14-30`).
  - `License.Register()` checks expiry once and then returns early (`src/CritterWatch.Mcp/Licensing/License.cs:28-54`; early return at `:30-31`, expiry check at `:48-51`).
  - So a console started on day 29 serves skills until it restarts. Any valid key also passes, whatever its plan.
  - No revocation.
- **Trial-to-paid flow.** None built in. Nothing can tell JasperFx that the trial was used.
- **Client support.** Every client that can reach the console's `/api/mcp` over HTTP: Claude Code, Cursor, VS Code Copilot and Codex.
- **Verdict.** Rule out for the library. The one defensible variant embeds **only CritterWatch's own 18 `wolverine-integrations-critterwatch-*` skills**, treating them as CritterWatch product documentation (decision D3). That is a pricing call, not a trial mechanism.

### (b) CritterWatch MCP as a thin proxy to a JasperFx-hosted endpoint that checks the license online (recommended, together with d1)

- **Effort.** About 4 to 5 dev-days for the hosted side (§6), plus about 1 day for `GuidanceTools` in CritterWatch.
- **Leak risk: low and bounded.**
  - The content stays on JasperFx servers.
  - There's no list-everything call, and responses stay under about 30k characters, below Claude Code's 50k spill-to-file limit.
  - Every fetch is attributed to an account.
  - The trial tier gets sections plus a small allowance of whole skills (D2).
  - The limit is the same as always: whatever the agent receives can be printed.
- **Trial-to-paid flow.**
  - The tier and deny envelopes carry the upgrade link: `{ error: "TrialLimit" | "TrialExpired" | "NotEntitled", message, upgradeUrl }`. That is the same stable-envelope style as `McpAuthorizationContext` (`src/CritterWatch.Mcp/Tools/McpAuthorizationContext.cs:73-101`).
  - When the account buys Professional or Enterprise (skills bundled) or an AI Skills SKU, the next call resolves to the paid tier. The customer changes nothing. For CritterWatch, that is the new license key they get anyway.
- **Expiry enforcement: online, on every call.**
  - The license payload `Id` equals the portal entitlement's `RegistryTokenId` for license entitlements (`EntitlementMaintenance.cs:251`, `CritterWatchLicenseSigner.cs:64`).
  - So the server can map key → Entitlement → Account, then check `Status == Active` and `now <= PeriodEnd`.
  - Don't rely on the weekly revoke worker. It gives 7 days' grace (`BackgroundWorkers.cs:41-114`), which a trial shouldn't get.
  - A reissued key gets a new `Id` (`EntitlementMaintenance.cs:527`), so the old key stops resolving.
  - Revoking in the portal takes effect immediately. That is the channel's first real revocation: today `EntitlementMaintenance.RevokeAsync` notes that a license "verifies offline, so there is nothing server-side" to revoke (`:571-575`).
- **Client support.** Same as (a), since the tools are ordinary.
- **Caveats.**
  - Task text leaves the customer's console. Disclose it, and give the guidance tools their own off switch.
  - The console needs outbound HTTPS.
  - The guidance tools must fail soft and never affect the monitoring tools.

### (c) The MCP Skills extension (SEP-2640) vs `get_guidance`-style tools

| | Skills extension | Tools (`find_guidance` / `get_guidance` / `load_skill` / `explain_diagnostic`) |
|---|---|---|
| **Content shape** | Whole files, with a manifest of every file's SHA-256 and size; `skills/list` enumerates everything | Sections chosen by the server, sized and metered per call |
| **Trial gating** | Poor: it is a bulk-download protocol | Good: refuse, meter or downgrade per call |
| **Clients (12/10 matrix)** | Claude Code (public beta, at most 100 skills per server, not in `-p`, the Agent SDK or cloud), Claude web, VS Code Copilot. Not Cursor. Codex unverified | Every MCP client |
| **Server SDK** | `ModelContextProtocol.AspNetCore` 2.4.0 (`Directory.Packages.props:700`). I didn't verify extension support | Supported today; CritterWatch already has about 40 tool classes |
| **Use in the MVP** | At most **one router skill**, telling the agent when to call the guidance tools. That one is fine to give away | **All the content** |

**Verdict:** tools, as on 12/10. The trial framing strengthens it: the extension's `skills/list` + `skills/get` is exactly the "dump everything" surface a trial must not have.

### (d) Better ideas prompted by the post

- **d1. The same hosted endpoint, exposed directly as a remote MCP server, with the license key as a bearer token (recommended, together with b).**
  - **Effort.** About 0.5 day on top of (b)'s service.
  - **Leak risk.** Same as (b).
  - **Expiry.** Same as (b), online.
  - **Clients.**
    - Claude Code: `claude mcp add --transport http jasperfx-guidance <url> --header "Authorization: Bearer <key>"`
    - Cursor: `mcp.json` with `url` + `headers`.
    - VS Code: `type: http`, with `inputs` prompting for the secret.
    - Codex: `url` + `bearer_token_env_var`. Check the Codex version.
    - claude.ai and Claude Desktop custom connectors expect OAuth, so they are out of the MVP.
  - **Why it matters.**
    - It needs **no package release at all**.
    - It reaches developers' coding agents on their laptops, where skills are used, rather than only agents attached to a deployed console.
    - The trial key works even if the evaluator never runs CritterWatch. That suits the AI-Skills-only buyer.
    - The `/api/mcp` proxy in CritterWatch then becomes the convenience front door that Jeremy's framing asks for.
- **d2. A Claude Code plugin as the installer.** One `jasperfx-ai-skills` plugin in a public JasperFx marketplace, containing:
  - the router skill;
  - `mcpServers` entry `{ type: "http", url, headers: { Authorization: "Bearer ${user_config.license_key}" } }`;
  - `userConfig.license_key` with `sensitive: true`.

  It takes about 0.5 day and works in Claude Code only. It is optional and comes after d1.
- **e. Bundle an AI Skills trial registry token into the CritterWatch trial (not one of the brief's options; for completeness).**
  - **Effort.** About 0.5 day. Add an `ai-skills-trial` SKU, then have `StartTrial` pass both SKU ids. Today the self-serve trial calls `GrantBundleAsync` with `[sku.Id]` only (`StartTrial.cs:230-241`); `BundledSkuIds` is expanded only by the Stripe webhook path.
  - **Leak risk: total.** The user gets the whole package, permanently, in `~/.nuget/packages` and the agent's skills directories.
  - **Expiry** stops updates only. Also verify (§7, R7): the weekly worker appends `EntitlementRevoked` but doesn't call `registry.RevokeAsync`, and tokens are minted with no expiry of their own.
  - **Verdict.** Not for self-serve. At most a manual admin grant for qualified leads, which is possible today with no deploy (create the SKU in `/admin/products`, then use the admin grant form).

### Summary

| Option | Effort | Leak | Expiry and revocation | Trial→paid | Clients |
|---|---|---|---|---|---|
| a. Embed in CritterWatch.Mcp | 1–1.5 d | Public on nuget.org | Offline, cached until restart, no revocation | Blind | All (through the console) |
| **b. CritterWatch proxy → hosted** | **~1 d CritterWatch + shared service** | Low, metered | **Online, every call** | **Deny envelope + automatic upgrade** | All (through the console) |
| c. Skills extension | 1–2 d + hosting | High (whole files) | Depends on the host | Weak | Claude Code beta, VS Code, Claude web |
| **d1. Hosted remote MCP** | **~4–5 d (shared service)** | Low, metered | **Online, every call** | **Same as b** | **All with remote HTTP + headers** |
| d2. Claude Code plugin wrapper | 0.5 d | Low | Same as d1 | Same as d1 | Claude Code |
| e. Trial registry token | 0.5 d | Total | Updates stop; copy kept | Strong email funnel, no product gate | All (files) |

**What could ship today, honestly:**
- A manual, lead-only (e) through the admin grant.
- A release-notes line saying that AI Skills evaluation through MCP for CritterWatch trials lands this week.

I'd also not push a half-built proxy into today's CritterWatch release against an endpoint that doesn't exist yet.

## 4. License changes

**What the signed format carries today** (`src/Shared/CritterStackLicenseKey.cs`, kept byte-identical in the portal's `Infrastructure/Licensing/CritterStackLicense.cs`):
- The fields are `Id`, `Name`, `Expiry`, `Plan` (free-form: Starter / Professional / Enterprise / Trial / Free), `MaxServices`, and five feature flags: Alerts, AuditLog, MultiTenancy, CustomThresholds, Operations. They sit in the payload class at `:34-55`.
- **There is no AI Skills flag**, and none for guidance or MCP.
- **The format isn't versioned.**
  - `Canonical()` signs a fixed colon-joined list of the 10 fields (`:96-113`).
  - The `"CritterWatch"` prefix is ignored by `Parse`, which takes `parts[1]` (`:64`, `:131-137`). A new prefix therefore can't version anything for verifiers already deployed.
  - `System.Text.Json` ignores unknown properties. A new field left *out* of the canonical form would be unsigned and could be tampered with.
  - A new field put *in* it changes the signed bytes, so **every deployed console would reject the key and drop to the Free tier**. That is a real trap.
- The portal's `Sku` already has `CritterWatchPlan`, the five flags, `MaxServices`, `TrialDays` and `BundledSkuIds`. There is no AI Skills field there either. The account-level answer is the `ai-skills-bundled` entitlement.

**Recommendation: no license format change for the trial.**
- The server decides the AI Skills entitlement from three facts:
  1. The signature is valid.
  2. `Plan` is `Trial`, `Professional`, `Enterprise`, and so on.
  3. The portal Entitlement found through `payload.Id`, together with the account's other entitlements, such as an `ai-skills-*` or `ai-skills-bundled` row.
- Trial keys from the portal already say `Plan = "Trial"`, and their `Id` already links to the account.
- **Expiry.**
  - The signed `Expiry` stays the offline ceiling, and CritterWatch's own features keep honouring it.
  - For guidance, the portal `Entitlement.PeriodEnd` and `Status` are authoritative. Sales can then extend a trial on the server without reissuing the key.
  - Trials get no 7-day grace.
- **Revocation** lives in the portal (`EntitlementRevoked`), checked on every call. Inside the portal, a Marten query on an indexed `Entitlement.RegistryTokenId` is cheap, and the portal's CLAUDE.md forbids in-memory caches anyway. A separate service could cache a decision for 5 to 15 minutes.
- **Keys with no portal entitlement.**
  - CritterWatch's own `tools/CritterWatch.LicenseGen` mints keys by hand, including a `Trial` preset with a 15-day default. Those keys have no portal entitlement.
  - Proposal: treat a genuine, unlinked key by its `Plan`. An unlinked Trial key gets the trial tier, metered by license `Id`, until its signed expiry.
  - `~/code/licensor` (`license-gen`, March 2024) signs an **older, incompatible** canonical: `Id:Name:Expiry:Type`. Its keys no longer verify, so it should be retired rather than extended.
- **Online gating also defends against a leaked private key.** `~/code/jasperfx-license.pkey` sits at the root of the code folder, next to the repositories. I didn't open it, but if it is the signing key, anyone with read access to `~/code` can mint licenses for any plan. An offline AI Skills flag would trust any such key. The online check also requires the key's `Id` to exist in the portal. Consider moving that file out of `~/code`.
- **Only if an offline AI Skills flag is ever needed**, for example for air-gapped buyers, version the format in a backward-compatible way:
  - Add `Features` (a string list) and `Hash2`, a signature over a v2 canonical that includes `Features`.
  - Keep `Hash` over the v1 canonical, so deployed verifiers keep accepting the key.
  - New verifiers prefer `Hash2` when it is present.
  - Not needed now.

## 5. CritterWatch code touch points (origin/main 8b9cb745d)

- **Registering the tools.** `src/CritterWatch.Mcp/CritterWatchMcpExtensions.cs:67-115`.
  - Tools are listed **explicitly** with `.WithTools<T>()`. The comment at `:83-85` warns that a `[McpServerToolType]` that is never listed "simply does not exist".
  - Add `.WithTools<GuidanceTools>()` there, ideally conditionally, behind its own option.
  - The read-only switch (`:117-120`) keeps any tool annotated `ReadOnly = true`, so guidance tools survive `ReadOnly` mode.
  - The error filter (`:122-123`, `McpToolErrors.cs:43-73`) automatically applies the unknown-argument refusal and the `ToolFailed` envelope.
  - Schemas are rewritten into a portable form for everything registered after `:65` (`makeSchemasPortable`, `:148-174`).
- **The new file.** `src/CritterWatch.Mcp/Tools/GuidanceTools.cs`, following the read-tool shape of `EventModelTools.cs:26-64` and `HealthTools.cs:20-40`: `[McpServerTool(ReadOnly = true, Destructive = false)]`, a static method with DI parameters, and a JSON string result.
- **Options.** `src/CritterWatch.Mcp/CritterWatchMcpOptions.cs:14-30`. Add `Guidance` settings: `Enabled` (default on once the service is live), `Endpoint` (default `https://<jasperfx host>/guidance`) and `Timeout`. They bind from `CritterWatch:Mcp:Guidance`, the same way `ReadOnly` is read lazily at `:54-60`.
- **How `McpLicenseGuard` gates today.**
  - Read tools call `McpLicenseGuard.IsAllowed()` and return a `LicenseMissing` envelope (`HealthTools.cs:34`, `EventModelTools.cs:51`, helper at `:131-132`).
  - Action tools go through `McpAuthorizationContext.EnforceAsync` (`McpAuthorizationContext.cs:66-125`): the license at `:73-82`, then RBAC (`ICritterWatchAuthorizer`) at `:84-102`.
  - The guard is a **boolean**: any valid, unexpired key, of any plan. It is **cached for the life of the process** (`McpLicenseGuard.cs:9,14-30`).
- **For guidance, the local guard is only a pre-check.**
  - Read the raw key from the same place: `CritterStackLicenseVerifier.ResolveFromEnvironment()` / `JasperFx:LicenseKey` (`CritterStackLicenseKey.cs:70-90`).
  - Send it as `Authorization: Bearer` to the hosted endpoint, and let the server decide the tier and expiry.
  - Pass along the agent's client name using the existing `McpAuthorizationContext.clientOf` (`:128-133`), which reads only the User-Agent, bounded. Also send the CritterWatch version.
  - Plan and expiry are available without caching through `CritterWatch.Services.Licensing.License.Plan` and `.IsExpired` (`src/CritterWatch.Services/Licensing/License.cs:88,92`). They can be used to say "your trial has expired" before calling out.
- **RBAC.** No capability is needed for the MVP: guidance isn't fleet data. If wanted later, add `guidance.read` to `src/CritterWatch.Services/Authorization/Capabilities.cs:18+`.
- **An existing gap worth fixing regardless.** The forever-cache in `McpLicenseGuard` means *all* CritterWatch MCP tools keep working after a trial license expires, until the console restarts (see the issue list).

## 6. The hosted endpoint: shape and effort

**Where it lives.** The portal is the fastest home: Marten, the entitlements, the license verifier and the registry client are already there.
- The proxy API fits the portal's rules as Wolverine.HTTP endpoints.
- The **remote MCP** front door (`MapMcp`) would probably trip the portal's `NoMinimalApiInvariantTests`. Either approve an exception or run a tiny separate MCP service that calls the portal's REST endpoints. That is decision D5.

**Content.**
- Ingest each `JasperFx.AiSkills` release from packages.jasperfx.net into Marten documents: one per section, with a stable id `skill#heading-slug`, the skill version, the frontmatter, and `covers.json`.
- Search with Marten full-text search.
- No vector store for the MVP.

**Tools.** The same four in both front doors.

| Tool | What it returns |
|---|---|
| `find_guidance(task, products?)` | Names, descriptions and section titles only |
| `get_guidance(task \| skill+section)` | The 1–3 best sections, under about 30k characters, with the version and the source skill |
| `load_skill(name)` | The whole SKILL.md: paid tiers unmetered or metered; trial gets CritterWatch's own skills plus N whole skills |
| `explain_diagnostic(idOrException)` | Driven by `covers.json` |

The server instructions tell the agent to prefer a locally installed skill with the same name.

**Entitlement resolver.**
1. Verify the signature.
2. Find the `Entitlement` by `RegistryTokenId == payload.Id`. This needs a Marten index.
3. Union the account's active entitlements.
4. Pick the tier: Trial, CritterWatch paid (skills bundled), AI Skills buyer, or unlinked-by-plan.
5. Check `PeriodEnd` strictly.

| Piece | Effort |
|---|---|
| Ingest + full-text search | 1 d |
| Resolver + index + tiers + per-account allowance | 1 d |
| Four endpoints + deny envelopes | 1 d |
| Usage records + metrics + trial follow-up integration (§7) | 0.5–1 d |
| MCP front door (in the portal, or a small service) + deploy (Caddy route, secrets) | 0.5–1 d |
| **Hosted total** | **~4–5 dev-days** |
| CritterWatch `GuidanceTools` + options + tests | ~1 d |
| Trial page and email setup snippets (Claude Code / Cursor / VS Code / Codex) | 0.5 d |
| Optional Claude Code plugin wrapper | 0.5 d |

## 7. Measurement: knowing the trial used the skills

Only the hosted design can measure use. Option (a) can't, unless it phones home, and (e) only sees package restores at the registry, if the registry logs them.

- **The record per call** (Marten document, or a daily rollup per account):
  - account id, license `Id` and tier;
  - tool, skill and section ids served, and the response size;
  - deny reason, if any;
  - client (User-Agent / `clientInfo`) and front door (direct vs CritterWatch proxy, plus the CritterWatch version);
  - timestamp.

  **Don't store raw task text by default.** Keep a hash or nothing, and say so in the trial terms. It is customer intent and can carry code.
- **Metrics.** Add counters next to the existing `CrmMetrics` meter (`Infrastructure/Telemetry/CrmMetrics.cs`), for example `crm.guidance.calls` and `crm.guidance.denied`, tagged by tier and tool.
- **Funnel definitions** (proposed):

| Stage | Definition |
|---|---|
| Activated | First guidance call within 7 days of trial start |
| Engaged | At least 3 distinct days, or at least 5 distinct skills |
| Upsell moment | A `TrialLimit` deny |
| Converted | The same account buys any `critterwatch-*` or `ai-skills-*` SKU within 30 days of the trial ending. Attribution is by account id, which the portal already has |

- **Use the existing touchpoints.**
  - The self-serve trial already opens a "Follow up CritterWatch trial" admin task after `FollowUpAfterDays` (`StartTrial.cs:260-279`). Add the usage summary to it.
  - It also sends `trial-7d` and `trial-1d` nudges (`BackgroundWorkers.cs:141-144`). Personalise them, for example "you used 9 skills, these 3 most".
  - The account activity projection can show a daily guidance line. Keep it rolled up so per-call rows don't flood it.

## 8. Risks and open decisions for Jeremy

| # | Decision | Recommended answer |
|---|---|---|
| D1 | Accept that the trial goes live **this week, server-side**, rather than inside today's package releases? | **Yes.** Today: a release-notes line, plus manual (e) only for hand-picked leads. The CritterWatch proxy comes in the next patch, once the endpoint is live. |
| D2 | What does a trial get? | **`get_guidance` sections without metering (a daily abuse cap, e.g. 200 calls), CritterWatch's own skills loaded whole, and up to 5 other whole-skill loads per trial** to judge quality. No resources, no list-all. One trial per email and domain is already enforced by `TrialClaim` (`StartTrial.cs:122-133, 247-258`; `OneTrialPerDomain: true`). |
| D3 | Are the 18 `wolverine-integrations-critterwatch-*` skills part of the CritterWatch license (unmetered for every CritterWatch tier)? | **Yes.** They are how-to-use-CritterWatch. Serve them through the hosted endpoint, not embedded. |
| D4 | Do the guidance tools in the CritterWatch console call JasperFx by default? (Task text leaves a self-hosted console.) | **On by default only for Trial-plan keys** (the evaluation is the point); paid consoles **opt in** with `CritterWatch:Mcp:Guidance:Enabled`. Document it. Air-gapped customers use the package. |
| D5 | Where does the endpoint run? | **The portal** for the REST API and data; the **remote MCP** front door either in the portal with an approved `MapMcp` exception (fastest) or as a small separate service. I lean towards the exception for speed. Revisit when the portal outgrows its single VM. |
| D6 | Must AI-Skills-only evaluators start a *CritterWatch* trial? | **Yes for the MVP.** The trial key works through the direct MCP endpoint without running CritterWatch. Retitle the trial page "CritterWatch + AI Skills trial". Add a dedicated AI Skills trial only if the funnel data asks for it. |
| D7 | Change the license format? | **No.** Decide on the server (§4). Use `Hash2` + `Features` only if an offline flag is ever needed. |
| D8 | Unlinked keys (made by hand with LicenseGen)? | **Honour them by `Plan`**, metered by license `Id`, until their signed expiry. |

**Risks:**
- **R1. Trial farming.** Mitigated by `TrialClaim` per email and domain, plus metering.
- **R2. Content ends up in local transcripts.** Inherent; accepted on 12/10.
- **R3. Hosted endpoint down.** It must not affect CritterWatch tools. Use short timeouts and a `GuidanceUnavailable` envelope.
- **R4. The license key is sent to JasperFx as a bearer secret.** It is JasperFx-issued, sent over TLS, and only its `Id` is logged.
- **R5. `McpLicenseGuard` caches forever.** It affects all CritterWatch MCP tools after a license expires. Fix it independently.
- **R6. The portal's `Entitlement` has no index on `RegistryTokenId`.** Confirmed: `MartenConfig.cs:63` registers the inline snapshot with no index on it. Add one before lookups happen on every call.
- **R7. Expired registry tokens may not be revoked at the registry (to verify).** `RevokeExpiredEntitlementsHandler` (`BackgroundWorkers.cs:73-114`) appends `EntitlementRevoked` and drops pending reveals, but doesn't call `registry.RevokeAsync`. Only `EntitlementMaintenance.RevokeAsync` (`:548-597`) and the saga's `RevokeToken` do. Mint requests carry no expiry, so unless JasperFx.PackageRegistry enforces expiry itself, lapsed AI Skills tokens keep working. This matters already for paid renewals, and doubly for option (e). The registry repository isn't local, so I couldn't confirm.
- **R8. Stale local checkouts.** The local CritterWatch and portal checkouts are behind their remotes, so anyone reading them should read the remote.

## 9. Proposed issues (titles only, not filed)

**jasperfx-portal**
1. Guidance: ingest JasperFx.AiSkills releases into sectioned Marten documents with full-text search (stable section ids, skill version, covers.json)
2. Guidance: license-key entitlement resolver (signature, Entitlement by license payload id, account entitlement union, strict trial PeriodEnd) + index on Entitlement.RegistryTokenId
3. Guidance: find_guidance / get_guidance / load_skill / explain_diagnostic endpoints with trial allowance and stable deny envelopes
4. Guidance: usage records per account, CrmMetrics counters, usage summary on the trial follow-up task and trial reminder emails
5. Guidance: remote MCP front door with bearer license key (portal MapMcp exception or a small sibling service)
6. Trial page and emails: "Evaluate the AI Skills" setup snippets for Claude Code, Cursor, VS Code and Codex
7. Verify: weekly RevokeExpiredEntitlements doesn't revoke registry tokens at JasperFx.PackageRegistry

**CritterWatch**

8. CritterWatch.Mcp: GuidanceTools proxying the JasperFx guidance service (CritterWatch:Mcp:Guidance options, timeout, fail-soft, ReadOnly-compatible)
9. McpLicenseGuard caches the license decision for the process lifetime, so an expired trial keeps MCP access until restart

**ai-skills**

10. Guarantee clean section splits (stable heading anchors) and ship covers.json in the JasperFx.AiSkills package for guidance ingest
11. Router skill `jasperfx-guidance`: when to call the guidance tools, and prefer a local skill of the same name

**Optional, later**

12. Claude Code plugin `jasperfx-ai-skills` in a JasperFx marketplace: router skill + remote MCP entry with a sensitive `userConfig` license key
13. Retire `~/code/licensor` (2024 canonical, incompatible with CritterStackLicenseVerifier)
