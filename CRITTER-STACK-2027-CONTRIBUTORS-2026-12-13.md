# Critter Stack 2027: contributors and numbers

Compiled 2026-12-13 from git history and the GitHub API.

**Scope.** For each repository, the commits between the point where the previous major line was branched off
(2026-11-09 for most) and the GA tag: Wolverine `origin/6.0`..`V7.0.1`, Marten `origin/9.0`..`V10.0.1`, Polecat
`origin/5.0`..`v6.0.0`, Fisher `origin/1.0`..`v2.0.0`, JasperFx `origin/2.0`..`v3.24.1`, Weasel `origin/9.0`..`v10.0.2`,
CritterWatch `origin/1.x`..`v2.0.0`, Alba `v8.5.3`..`v9.0.0`, critterstack everything up to `v1.0.0`, and Bobcat,
AI Skills and CritterStackSamples from 2026-11-09 to `v1.3.7`, `V1.19.0` and `main`. A person is listed when they are
the author of a commit in that range or named in a `Co-authored-by` trailer. Bots and AI co-authors are left out.

## Contributors

```markdown
* [Jaedyn Tonee](https://github.com/Hawxy) -- Wolverine, Alba
* [Anne Erdtsieck-Wijnen](https://github.com/erdtsieck) -- Wolverine, Marten, JasperFx, AI Skills
* [Jakob Tikjøb Andersen](https://github.com/jakobt) -- Wolverine, Weasel
* [Eric Sondergard](https://github.com/esond) -- Wolverine, Marten, AI Skills
* [Tibor Major Martin](https://github.com/majormartintibor) ([@attrectomma](https://github.com/attrectomma)) -- Wolverine, JasperFx, Bobcat, critterstack
* [Marko Lahma](https://github.com/lahma) -- Wolverine, Marten, Fisher, Weasel
* [Laurence Gillian](https://github.com/uniquelau) -- Wolverine
* [Ben Edwards](https://github.com/elexisvenator) -- Wolverine, Marten, JasperFx
* [James (Clay) Davis](https://github.com/jcd1991) -- Wolverine
* [@Hulkstance](https://github.com/Hulkstance) -- Wolverine, JasperFx
* [Daniel Winkler](https://github.com/danielwinkler) -- Wolverine
* [Oskar Dudycz](https://github.com/oskardudycz) -- Wolverine
* [Santiago](https://github.com/santiag00) -- Wolverine
* [@menes97](https://github.com/menes97) -- Wolverine, JasperFx
* [Adrian Wright](https://github.com/cyclr-adrian) -- Wolverine, Weasel
* [Ramaz Bluashvili](https://github.com/RandomTIP) -- Wolverine
* [Robert Putnam](https://github.com/thechucklingatom) -- Wolverine
* [@Migra93](https://github.com/Migra93) -- Wolverine
* [Chris Canal](https://github.com/carcer) -- Wolverine
* [Sven Claesson](https://github.com/svenclaesson) -- Wolverine
* [Jonas Forsberg](https://github.com/JonasHedinForsberg) -- Wolverine
* [Artur Góra](https://github.com/artur-gora-onerail) -- Wolverine
* [Yves Bandi](https://github.com/YvesBandi) -- Wolverine
* [Mina Kadis](https://github.com/MinaKadis) -- Wolverine
* [@mkusaka](https://github.com/mkusaka) -- Wolverine
* [Adam Zálešák](https://github.com/adamzalesak) -- Wolverine
* [Adam Quintana](https://github.com/AwkEng) -- Wolverine
* [Rannyere Almeida](https://github.com/Rannyere) -- Wolverine
* [Mojmír Chabroň](https://github.com/nexware-sk) -- Wolverine
* [Efe İnal](https://github.com/efeesrefinal) -- Wolverine
* [Aleksander Barszczewski](https://github.com/alekbarszczewski) -- Wolverine
* [Aleš Dvořák](https://github.com/alesdvorakcz) -- Wolverine
* [Furkan Taşçı](https://github.com/Esquetta) -- Marten, JasperFx
* [Mohamed Amine](https://github.com/hiddentn) -- Marten
* [David Pipes](https://github.com/davidpipes) -- Marten
* [@Noblix](https://github.com/Noblix) -- Marten
* [Niels Audoor](https://github.com/NielsAudoor) -- Polecat
* [Joel Reinford](https://github.com/jovball) -- Weasel
* [Kostas Gkoutis](https://github.com/kgkoutis) -- Alba
* [Jeremy Rich](https://github.com/jrichza) -- Bobcat
```

## Numbers

```markdown
| Part of the release train | Issues closed | Pull requests merged | Commits |
|---|---:|---:|---:|
| Wolverine 7.0 | 499 | 418 | 837 |
| Marten 10.0 | 204 | 192 | 362 |
| Polecat 6.0 | 138 | 130 | 229 |
| Fisher 2.0 | 115 | 117 | 207 |
| JasperFx 3 | 144 | 134 | 198 |
| Weasel 10.0 | 66 | 82 | 113 |
| Alba 9.0 | 11 | 8 | 16 |
| Bobcat 1.3 | 70 | 69 | 112 |
| critterstack 1.0 | 78 | 6 | 165 |
| CritterWatch 2.0 | 93 | 5 | 189 |
| AI Skills 1.19 | 52 | 73 | 85 |
| CritterStackSamples | 15 | 12 | 99 |
| **Total** | **1,485** | **1,246** | **2,612** |
```

How each column was counted:

- **Issues closed:** issues closed as completed in the repository during its window (GitHub search,
  `is:issue is:closed reason:completed closed:<start>..<end>`).
- **Pull requests merged:** pull requests merged into the default branch during the window.
- **Commits:** non-merge commits in the range above.
- Windows run from 2026-11-09 to each GA tag's date (2026-12-09 for Polecat and Fisher, 2026-12-11 for most,
  2026-12-12 for the samples), except Alba (2026-07-11 to 2026-11-11) and critterstack (from 2026-11-30).

## Notes

- Names are the ones on each GitHub profile, or the git author name when the profile has none. "Tonee" for Jaedyn
  comes from Jeremy; the profile shows only the first name.
- Tibor Major Martin's commits are authored as `majormartintibor` and the pull requests were opened from
  `attrectomma`; one bullet carries both.
- `Noblix` appears only as a `Co-authored-by` on one Marten commit, with an address that is not a GitHub one. The
  profile github.com/Noblix exists under that name; worth a glance before publishing.
- Aleš Dvořák (wolverine#5453) is listed at Jeremy's request. His fix merged on 2026-11-09 just before the 6.0
  branch point, so it shipped in Wolverine 6.64 and is outside the commit range and the Wolverine numbers.
  Aleksander Barszczewski's Marten pull request (marten#5841) landed the same way before the 9.0 branch point,
  which is why he is listed for Wolverine only.
- Babu Annamalai and Erik Shafer have no commits in these ranges.
- critterstack and CritterWatch show few pull requests because most of their work was pushed straight to main
  during the local-gate period.
