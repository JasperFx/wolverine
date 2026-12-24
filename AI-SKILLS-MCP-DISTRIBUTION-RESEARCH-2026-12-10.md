# Distributing the JasperFx AI Skills through MCP: research and design note

2026-12-10. Research only: no code changed, no issues filed. Revised the same day for Jeremy's clarification: "I see the MCP distribution as a supplement to our current distribution."

## 1. Recommendation

The `JasperFx.AiSkills` NuGet package stays the product. MCP is an extra, always-current channel for people who already hold a JasperFx licence. It should add what files on disk can't: finding the right guidance for a task across all 138 skills, looking up a diagnostic, and sitting next to CritterWatch's live view of the system. Build one JasperFx-hosted guidance service. Make the CritterWatch and critterstack MCP endpoints, and optionally a remote endpoint JasperFx hosts, thin front doors that pass a credential through to it. The service resolves any credential to the customer's *account*. A customer who owns both products is then recognised once, gets the richer tier, and has a single budget. Because MCP isn't the product, protection only has to stop this channel from becoming a free substitute for the package. It doesn't need to guard secrecy at all costs. So: keep the content server-side (never bundle it in CritterWatch), offer no "dump everything" call, attribute every fetch to an account, and check entitlement online. That last step also gives today's offline licence its first revocation. Quotas can be generous. Loading a whole skill is fine for AI Skills buyers and, metered, for paid CritterWatch holders. Synthesis, watermarking and encryption are overkill. Air-gapped customers use the package, as they would anyway.

## 2. Current state

### The skills (`~/code/ai-skills`)

- **138 skills**, one directory each under `skills/`, following the [agentskills.io spec](https://agentskills.io/specification). Each has a `SKILL.md` with YAML frontmatter: `name`, `description`, `license: Proprietary` and `metadata.{applies_to, tags, added_in, covers}`. There are 36 `references/*.md` files. The library is about 500k words in total, roughly 650k+ tokens and 4.2 MB on disk. Single `SKILL.md` files run up to about 30 KB, and whole skill folders up to 272 KB.
- **It is a paid product, not public.** `JasperFx/ai-skills` is a **private** GitHub repo under a proprietary licence that forbids redistribution. It is sold through the portal (SKUs like `ai-skills-solo`) and delivered as the `JasperFx.AiSkills` NuGet content package from `packages.jasperfx.net`, installed with the [AgentSkills CLI](https://github.com/mysticmind/agentskills-cli) using a per-customer registry token that can be revoked. There is no Claude Code plugin or marketplace distribution.
- **What *is* public**: the docs site ai-skills.jasperfx.net shows each skill's title, description, applies-to, tags and "added in", with a "Buy" banner in place of the body. `covers.json` is also public (it maps exception ids to skill names). The *catalogue* is public and the *content* is not.

### CritterWatch MCP and licensing (private repo, summarised)

- `CritterWatch.Mcp` is an opt-in NuGet built on the official C# `ModelContextProtocol.AspNetCore` SDK. It runs as **stateless** streamable HTTP at `/api/mcp` on the customer's own self-hosted console. It offers about 40 explicitly registered tool classes. Every tool is gated on the licence (`McpLicenseGuard`), and action tools also need an RBAC capability check (`ICritterWatchAuthorizer`). The deny responses are stable JSON envelopes. A `ReadOnly` switch removes every action tool.
- **The licence is a string held in configuration** (`JasperFx:LicenseKey`; the Aspire `WithJasperFxLicense()` helper sets it). It is a signed payload: id, name, expiry, plan, and a few feature flags. It is **verified offline** against an embedded public key, with **no online check, no machine binding and no revocation**. The portal issues these keys, including a self-serve 30-day trial. Older keys were made by hand with the `license-gen` CLI.
- **There is no AI Skills flag in the licence.** Adding one changes the signed bytes, so it would need a versioned format. The portal already holds an entitlement per account per product, so it is cheaper to decide entitlement on the server.

### critterstack (`~/code/critterstack`, public, MIT)

- It is a `dotnet tool` serving one host on `localhost:5525`, including a stateless MCP endpoint at `/api/mcp` with about 95 tools. It listens on **loopback only, with no authentication**. `critterstack setup` writes the server into a repository's `.mcp.json` and installs Claude Code hooks. State lives per user in `~/.critterstack`.
- **There is no licence concept and no machine registration today.** Because the code is MIT, any gate inside critterstack can be deleted by a fork. It can only be a *proxy* that carries a credential to a service JasperFx controls.

## 3. How MCP can carry skill content

| Primitive | Who drives it | Fit for licensed skills |
|---|---|---|
| **Tools** | Model calls them | Best. The server decides what each call returns, so it can retrieve, meter and refuse. It is the only primitive every client supports. |
| **Resources** | Host or user reads them by URI | Poor. `resources/list` + `resources/read` invites wholesale dumping. |
| **Prompts** | User invokes them as slash commands | Useful for a few entry points (for example `/critterwatch:diagnose`). They are templates, not a store of knowledge. |
| **Sampling** | Server asks the client's model | No gain, and support is patchy. |
| **Skills extension** ([SEP-2640](https://modelcontextprotocol.io/seps/2640-skills-extension), Final) | Host lists and loads skills | Best native user experience. It hands over whole files. |

**The Skills extension.** Servers implement `skills/list` and `skills/get`, and each file is a resource under `skill://…`. A manifest **must** list every file with its SHA-256 digest and size, and hosts check the bytes against it ([overview](https://modelcontextprotocol.io/extensions/skills/overview)). Claude Code supports it in public beta: v2.1.331+, skills named `<server>:<skill>`, **at most 100 skills per server**, not in `claude -p`, the Agent SDK or cloud sessions. Claude Code also warns that the same skill served by both a plugin or local install and a server shows up twice ([Claude Code MCP docs](https://code.claude.com/docs/en/mcp)). For a supplement, that argues against re-serving the library this way. AI Skills buyers already have the skills installed. The 100-skill cap is below our 138. And serving every file through the extension gives CritterWatch-only holders the package for free.

### Client support (December 2026)

| Client | Tools | Resources | Prompts | Sampling | Skills ext. |
|---|---|---|---|---|---|
| Claude Code | yes | yes, `@server:uri` (plain text in `-p`) | yes, `/server:prompt` | not documented | yes, public beta |
| Claude (web) | yes | yes | yes | no | yes |
| Claude Desktop (chat) | yes | yes | yes | no | no |
| VS Code + Copilot | yes | yes | yes | yes | yes |
| Cursor | yes | yes | yes | not listed | no |
| ChatGPT | yes | – | – | – | partial |

Sources: [MCP extension client matrix](https://modelcontextprotocol.io/extensions/client-matrix) ([source](https://github.com/modelcontextprotocol/modelcontextprotocol/blob/main/docs/extensions/client-matrix.mdx)), [Claude Code MCP](https://code.claude.com/docs/en/mcp), [VS Code MCP](https://code.visualstudio.com/docs/copilot/customization/mcp-servers), [Cursor MCP](https://cursor.com/docs/mcp). In Claude Code, a text tool result over **50,000 characters is saved to a file**, and every result also lands in the local session transcript. Keep responses well under that.

**Packaging facts.** Agent Skills are folders with a `SKILL.md`, loaded progressively: name and description first, then the body, then the references ([agentskills.io](https://agentskills.io/specification), [Claude Code skills](https://code.claude.com/docs/en/skills)). Claude Code also distributes skills through plugins and marketplaces. SEP-2640 is the only first-party way for a server to *provide* skills. Delivering content piece by piece without handing over the files takes tools.

**How others do it.** [Context7](https://context7.com/docs/plans-pricing) uses API keys with monthly call quotas and returns 429 with `Retry-After` when a key exceeds them ([API guide](https://context7.com/docs/api-guide)). Mintlify runs a separate **authenticated** MCP endpoint that returns only what the user's groups allow ([Mintlify MCP](https://mintlify.com/docs/ai/model-context-protocol)). Zuplo checks the entitlement **at request time** against the live subscription ([Zuplo](https://zuplo.com/blog/monetize-an-mcp-server)). Remote servers authenticate with the [MCP authorization spec](https://modelcontextprotocol.io/specification/2025-06-18/basic/authorization) (OAuth 2.1) or a bearer header.

## 4. Threat model, now that MCP is a supplement

The question changes from "how do we keep the content secret?" to "how do we make sure this channel doesn't undercut the package?". The answer depends on who is asking:

| Who | Has the files already? | What we protect against | Quotas | Whole-skill loads |
|---|---|---|---|---|
| AI Skills buyer | Yes | Nothing about secrecy. Only abuse and cost (for example a token shared across a company) | A high ceiling no real user reaches | Yes, unmetered |
| CritterWatch paid, no AI Skills | No | The channel becoming a free substitute for the package | Generous, counted as distinct skills per rolling 30 days | Yes, metered (start at about 25 distinct skills a month); CritterWatch's own ~15 skills unmetered |
| CritterWatch trial | No | A 30-day bulk download | Tight | Sections only, plus CritterWatch's own skills |
| Free plan / none | No | Everything | – | Catalogue and `explain_diagnostic` pointers only |

At about 25 distinct skills a month, a paid CritterWatch-only holder needs five or more months of steady, logged use to cover the library. That is reasonable usage, not a back door. Anyone who wants the files sooner should buy the package, and the tool's deny envelope should say exactly that.

**Still matters:**
- Content stays on JasperFx's server. A bundle in CritterWatch can be extracted, and one licence leaks it to everyone.
- No call that lists or returns everything.
- Every fetch is attributed to an account.
- Entitlement is checked online, so trials end and revocation works.
- Responses stay small.

**Now overkill:**
- Server-side synthesis.
- Per-licence watermarking.
- Encryption at rest.
- Sweep detection beyond a simple alert.
- *Any* metering for AI Skills buyers beyond a ceiling against abuse.

The honest limit hasn't changed. Anything the agent receives can be printed and ends up in local transcripts. With MCP as a supplement, that limit matters much less.

## 5. Entitlement: two channels, one customer

**Who gets the MCP channel.** Both groups get it, for different reasons. AI Skills buyers get convenience: no NuGet feed setup on a new machine, always the latest version, cross-skill search and diagnostic lookup. CritterWatch paid holders get it as a bundled perk, tiered as in §4. It is also a natural upsell to the package. Trials and the Free plan get the limited tiers. Whether CritterWatch's own skills count as part of CritterWatch rather than of AI Skills is a pricing decision (§8).

**Recognising one customer who has both.** Decide everything on the server, at the **account** level:

1. The service's token exchange accepts any JasperFx credential. That covers a CritterWatch licence key (signature-checked, then looked up by licence id), an AI Skills registry token (looked up by the package registry's token id), or a device token from `critterstack login`.
2. Each credential resolves to the portal **Account** that owns it. The short-lived token the service issues carries the account id and the **union** of that account's active entitlements. The best tier wins. The credential that was presented makes no difference.
3. Quotas and the audit log are kept **per account**, with installation or machine as a secondary dimension. A customer using both the CritterWatch console and critterstack on a laptop gets one budget and one check per token lifetime, not one per front door.
4. No change to the licence format: CritterWatch keeps verifying offline for its own features.
   - Licences cut by hand with `license-gen` before the portal existed aren't linked to an account. They resolve to "CritterWatch paid, unlinked" until an admin links them.
   - Confirm that the portal stores the licence id on the entitlement it fulfils.

**Living alongside the package.**
- The server instructions tell the agent to prefer an installed local skill of the same name, and to use the MCP tools for search, diagnostics and skills that aren't installed. That avoids loading the same skill twice.
- Every response carries the skill's version, so drift between a pinned package and the always-current service is visible.
- On a developer machine, critterstack can offer `critterstack login --nuget`. It reuses the registry token the AI Skills buyer already has in `NuGet.Config`, opt-in and never read silently. That answers "which licence does a laptop hold?" for most developers.

## 6. Architecture options

### A. JasperFx-hosted guidance service, with CritterWatch MCP as a front door (recommended)

- **Shape.** A small JasperFx service, either a feature of the portal or a sibling of the package registry, holds the skills split into sections, with a search index and the account-level token exchange from §5. `CritterWatch.Mcp` adds licence-gated *read* tools (they also work in `ReadOnly` mode):
  - `find_guidance(task, products?)`: names and descriptions only, which are already public.
  - `get_guidance(task)`: the 1–3 most relevant sections, about 8k tokens at most.
  - `load_skill(name)`: a whole `SKILL.md` plus one reference at a time, metered by tier.
  - `explain_diagnostic(idOrException)`: driven by `covers.json`.

  No resources, no list-everything call.
- **Agent user experience.** Good in every client, because these are only tools. Allowing `load_skill` for entitled tiers removes most of the quality risk of sections-only retrieval.
- **What a user can still extract.** Whatever their tier lets them load, attributed to their account.
- **Offline.** None. CritterWatch's core features stay offline, and only the guidance tools need the network.
- **Cost.**
  - ai-skills: a build step that emits the section index (small).
  - JasperFx: the service, the token exchange that accepts any credential, quotas per account and an audit log. This is the bulk of the work; the portal already has entitlements and revocable tokens (medium).
  - CritterWatch: one tool class, an HttpClient and a `guidance.read` capability (small).
- **Risks.** Customer task text leaves a self-hosted console. JasperFx owns the uptime.
- **Variant.** The same service can speak MCP itself at a remote endpoint with a bearer token, as Context7 and Mintlify do. With the supplement framing, this is the simplest front door for AI Skills buyers.

### B. Encrypted bundle shipped in CritterWatch, unlocked by the licence

The licence check runs on the client and can be patched out. One trial key recovers the content key forever, and the decrypted text sits in memory. The supplement framing removes B's only advantage, offline use: air-gapped customers buy the package. **Recommend against.**

### C. critterstack as a local proxy using a registered credential

- **Shape.** `critterstack login` uses a [device authorization grant](https://www.rfc-editor.org/rfc/rfc8628) against the portal, or the `--nuget` opt-in from §5. It stores a token in `~/.critterstack`. A `GuidanceTools` class on the existing `/api/mcp` forwards to A's service.
- **Agent user experience.** The best of the three for developers: critterstack is already in each repository's `.mcp.json`.
- **What a user can still extract.** The same as A. The MIT proxy can be rewritten, which is fine. Don't cache content on disk.
- **Offline.** None.
- **Cost.** Small in critterstack. The portal's device tokens are medium.
- **Risks.** The port has no authentication, so any local process can spend the account's budget. Generous quotas make this a minor issue.

A and C share one service. Build A's service first, and C becomes an inexpensive second front door.

## 7. Protection techniques, ranked by value against cost

1. **Server-side content with tool-only access** (high value, low cost). No resources, no list-everything call, responses under Claude Code's spill-to-file threshold.
2. **Account-level online entitlement with short-lived tokens** (high value, medium cost). It gives trial expiry, revocation, the tiers and one customer recognised across both products.
3. **Quotas per account by tier** (high value, low cost). Count distinct skills, so ordinary repeated use is never penalised. Keep them loose for paid users.
4. **An audit log per account** (medium value, low cost). It underpins abuse handling and upsell conversations.
5. **Public catalogue, private bodies** (medium value, free).
6. **Server-side synthesis** (low value, high cost). JasperFx pays for inference, it can contradict the curated text, and the facts still leak. Overkill now.
7. **Watermarking per licence** (low value). It only survives verbatim republication. Never use zero-width characters, which can leak into generated code. Overkill now.
8. **Encryption at rest in a NuGet package** (very low value). See B.

## 8. Open questions for Jeremy

1. **Tiers.** Do paid CritterWatch holders without AI Skills get metered whole-skill loads, or sections only? Is about 25 distinct skills a month the right starting point? Do trials and the Free plan get anything beyond the catalogue?
2. **Do CritterWatch's own skills (about 15 `wolverine-integrations-critterwatch-*`) belong to the CritterWatch licence**, unmetered for every CritterWatch customer?
3. **Is online-only acceptable for CritterWatch's MCP?** Task text would go to JasperFx. Is "use the package" the answer for air-gapped customers?
4. **Identity.** Is the account the unit of entitlement, as proposed? Is `critterstack login --nuget`, which reuses the registry token, acceptable as an opt-in?
5. **Hosting.** Inside the portal, or a separate service (the portal is a single VM today)?

## 9. Suggested first step, and issues to file if agreed

**First step: a two-day spike before building infrastructure.** Generate the section index from `ai-skills`. Put a throwaway local `get_guidance` / `load_skill` over it. Run 10–15 real tasks (saga with timeout, DCB handler, Kafka setup, a `covers.json` diagnostic) four ways: no skill, sections only, MCP `load_skill`, and the package installed locally. This settles two things: whether sections alone are good enough for the trial tier, and whether MCP adds anything for someone who already has the package, such as cross-skill search or diagnostic lookup. The second is the case for a supplement.

Draft issue titles, not filed:

- ai-skills: *Emit a sectioned guidance index (stable section ids, frontmatter metadata, version) at build time*
- jasperfx-portal: *Guidance service: section and whole-skill retrieval with tier quotas per account and an audit log*
- jasperfx-portal: *Account-level token exchange: accept a CritterWatch licence, an AI Skills registry token or a device token, and issue a short-lived token carrying the union of entitlements*
- CritterWatch: *CritterWatch.Mcp: licence-gated `find_guidance` / `get_guidance` / `load_skill` / `explain_diagnostic` read tools backed by the JasperFx guidance service (opt-in, ReadOnly-compatible, `guidance.read` capability)*
- critterstack: *`critterstack login` (device flow, opt-in `--nuget`) and a proxied guidance tool on `/api/mcp`, with no on-disk content cache*
- ai-skills: *Spike: a single thin router skill served through the MCP Skills extension (SEP-2640) that points the agent at the guidance tools*
