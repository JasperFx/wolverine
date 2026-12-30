#!/usr/bin/env node
// Writes Bobcat specifications, rendered as Given/When/Then, into the documentation pages that ask for them.
// It works the way mdsnippets does for code samples: a page marks where a specification goes, this script
// overwrites what is between the markers, and the result is committed, so the docs build needs no .NET.
//
// In a page:
//
//   <!-- spec: An actor keeps its state -->
//   <!-- endSpec -->
//
// names a [BobcatFeature] and renders every specification in it, grouped by rule. To render one specification,
// name it as `Feature/scenario` (the scenario is the method name read as a sentence):
//
//   <!-- spec: An actor keeps its state/readings are handled in the order they were sent -->
//   <!-- endSpec -->
//
//   npm run specs                  # build the spec projects, then rewrite the pages
//   npm run specs -- --no-build    # read the spec projects as they were last built
//   npm run specs -- --check       # change nothing; exit 1 when a page is out of date
//
// The specifications are read from the build (`dotnet bobcat preview --json`), not from a run: nothing is started,
// and no database is needed. A marker that names nothing is an error, as a missing snippet is.

import { execFileSync } from 'node:child_process';
import { readdir, readFile, writeFile } from 'node:fs/promises';
import { dirname, join, relative } from 'node:path';
import { fileURLToPath } from 'node:url';

// The spec projects whose specifications the documentation may include, relative to the repository root
// GH-6951 / GH-6952: the actor specifications of the document stores live beside those stores' own test servers
// GH-7095: and those of each slot transport in a project of their own
const projects = ['src/Testing/ActorTests', 'src/Testing/ActorTransportTests', 'src/Persistence/RavenDbTests', 'src/Persistence/CosmosDbTests'];

const framework = 'net10.0';
const sourceUrl = 'https://github.com/JasperFx/wolverine/blob/main';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const docs = join(root, 'docs');
const flags = new Set(process.argv.slice(2));
const check = flags.has('--check');

function loadSpecs(project) {
  const args = ['bobcat', 'preview', project, '--framework', framework, '--configuration', 'Release', '--json'];
  if (flags.has('--no-build')) args.push('--no-build');

  const json = execFileSync('dotnet', args, { cwd: root, encoding: 'utf8', maxBuffer: 256 * 1024 * 1024,
    stdio: ['ignore', 'pipe', 'inherit'] });

  return JSON.parse(json).specs.map(spec => ({ ...spec, project }));
}

const escape = text => text.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
  .replace(/\{\{/g, '&#123;&#123;');

// A step's values are spans of its text. Each is set as code, unless the whole step is one value
function renderText(step) {
  const text = step.text;
  const spans = (step.values ?? [])
    .map(([start, length]) => ({ start, end: start + length }))
    .filter(x => !(x.start === 0 && x.end >= text.length))
    .sort((a, b) => a.start - b.start);

  let rendered = '';
  let at = 0;
  for (const span of spans) {
    if (span.start < at || span.end > text.length) continue;
    const value = text.slice(span.start, span.end);
    if (value.includes('`') || value.trim() === '') continue;

    rendered += escape(text.slice(at, span.start)) + '`' + value + '`';
    at = span.end;
  }

  return rendered + escape(text.slice(at));
}

// A long values cell, one line per member, as Bobcat's own ValueLines breaks it (bobcat#979): only past 60 characters,
// and only at a ", " outside quotes and brackets where a member's name and a colon follow, or before a trailing "tagged"
function valueLines(text) {
  if (!text || text.length <= 60) return [text ?? ''];

  const opensMember = at => /^[A-Za-z_][A-Za-z0-9_.]*: /.test(text.slice(at));
  const lines = [];
  let start = 0;
  let depth = 0;
  let quoted = false;

  for (let i = 0; i < text.length; i++) {
    const c = text[i];
    if (quoted) {
      if (c === '\\') i++;
      else if (c === '"') quoted = false;
      continue;
    }

    if (c === '"') { quoted = true; continue; }
    if ('([{'.includes(c)) { depth++; continue; }
    if (')]}'.includes(c)) { depth--; continue; }
    if (depth !== 0) continue;

    if (c === ',' && text[i + 1] === ' ' && opensMember(i + 2)) {
      lines.push(text.slice(start, i + 1));
      start = i + 2;
      i++;
    } else if (c === ' ' && text.startsWith(' tagged ', i) && i > start) {
      lines.push(text.slice(start, i));
      start = i + 1;
    }
  }

  lines.push(text.slice(start));
  return lines.length < 2 ? [text] : lines;
}

const cell = value => valueLines(value).map(x => escape(x).replace(/\|/g, '\\|')).join('<br>');

// Bobcat 1.6 (bobcat#979) moves an object argument too long for the step's sentence into a grid under the step. Drawn
// as a Markdown table under its list item, as `bobcat preview --docs` draws it
function renderGrid(grid, indent) {
  return [
    '',
    `${indent}| ${grid.columns.map(cell).join(' | ')} |`,
    `${indent}| ${grid.columns.map(() => '---').join(' | ')} |`,
    ...grid.rows.map(row => `${indent}| ${row.map(cell).join(' | ')} |`),
    ''
  ];
}

function renderSpec(spec) {
  const lines = [`*${escape(spec.scenario)}*${spec.pending ? ' (planned, not built yet)' : ''}`, ''];
  for (const step of spec.steps) {
    const indent = '  '.repeat(step.depth ?? 0);
    lines.push(`${indent}- **${step.keyword}** ${renderText(step)}`);
    if (step.grid?.columns?.length) lines.push(...renderGrid(step.grid, indent + '  '));
  }

  return lines.join('\n');
}

function sourceLink(specs) {
  const files = [...new Set(specs.map(x => `${x.project}/${x.file}`))];
  const links = files.map(file => `<a href='${sourceUrl}/${file}' title='Specification source'>${file.split('/').pop()}</a>`);
  return `<sup>Specification: ${links.join(', ')}</sup>`;
}

function render(specs) {
  const inOrder = [...specs].sort((a, b) => a.file.localeCompare(b.file) || a.line - b.line);
  const parts = [];
  let rule;
  for (const spec of inOrder) {
    if (spec.rule && spec.rule !== rule) parts.push(`**Rule: ${escape(spec.rule)}**`);
    rule = spec.rule;
    parts.push(renderSpec(spec));
  }

  parts.push(sourceLink(inOrder));
  return parts.join('\n\n');
}

async function markdownFiles(directory) {
  const found = [];
  for (const entry of await readdir(directory, { withFileTypes: true })) {
    if (entry.name === 'node_modules' || entry.name === '.vitepress') continue;
    const path = join(directory, entry.name);
    if (entry.isDirectory()) found.push(...await markdownFiles(path));
    else if (entry.name.endsWith('.md')) found.push(path);
  }

  return found;
}

const marker = /(<!--\s*spec:\s*(.+?)\s*-->)[\s\S]*?(<!--\s*endSpec\s*-->)/g;

const pages = [];
for (const file of await markdownFiles(docs)) {
  const text = await readFile(file, 'utf8');
  if (text.includes('<!-- spec:')) pages.push({ file, text });
}

if (pages.length === 0) {
  console.log('No page asks for a specification.');
  process.exit(0);
}

const specs = projects.flatMap(loadSpecs);
const missing = [];
let stale = 0;

for (const page of pages) {
  const name = relative(root, page.file);
  const updated = page.text.replace(marker, (_, open, wanted, close) => {
    const one = specs.filter(x => x.id === wanted);
    const matched = one.length > 0 ? one : specs.filter(x => x.feature === wanted);
    if (matched.length === 0) {
      missing.push(`${name}: no specification or feature is named '${wanted}'`);
      return `${open}\n${close}`;
    }

    return `${open}\n${render(matched)}\n${close}`;
  });

  if (updated === page.text) continue;

  stale++;
  if (check) console.log(`Out of date: ${name}`);
  else {
    await writeFile(page.file, updated);
    console.log(`Updated ${name}`);
  }
}

for (const problem of missing) console.error(problem);
if (missing.length > 0) process.exit(1);
if (check && stale > 0) {
  console.error('Run `npm run specs` and commit the result.');
  process.exit(1);
}

if (stale === 0) console.log('Every specification in the documentation is up to date.');
