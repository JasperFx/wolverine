import subprocess, os, re, sys
S=os.path.dirname(os.path.abspath(__file__))
H=os.path.expanduser('~/code')
repos={'jasperfx':('origin/main','JasperFx 3.x (the final release for the .NET 11 wave)'),
       'weasel':('origin/master','Weasel 10.0'),'marten':('origin/master','Marten 10.0'),
       'polecat':('origin/main','Polecat 6.0'),'fisher':('origin/main','Fisher 2.0'),'wolverine':('origin/main','Wolverine 7.0')}
def git(d,*a): return subprocess.run(['git','-C',d,*a],capture_output=True,text=True).stdout
for r,(head,rel) in repos.items():
    d=f'{H}/{r}'; base=open(f'{S}/{r}.base').read().strip()
    added=set(l for l in open(f'{S}/{r}.added').read().split() if l)
    rows=[]
    for line in open(f'{S}/{r}.numstat'):
        a,b,f=line.split('\t'); f=f.strip(); rows.append((int(a)+int(b),f))
    def prs(f):
        out=git(d,'log','--format=%s',f'{base}..{head}','--',f)
        seen=[]
        for m in re.findall(r'#\d+',out):
            if m not in seen: seen.append(m)
        return ' '.join(seen[:6])
    L=[f"Manual review of every documentation page that is new or substantially changed for **{rel}**, as part of the gate for the final release. Read each page in full and check it is accurate against the shipped code, is in Jeremy's voice, still gets its samples from compiled tests, and has working links.",
       "",
       f"Baseline: `{base}`, the last {r} release on the previous major. Generated from `git diff {base} {head.split('/')[1]} -- docs`. The coordinator adds pages here as more docs land before the release. Tick a page once it's reviewed.",
       "","### New pages"]
    new=[f for _,f in sorted(rows,reverse=True) if f in added]
    L+= [f"- [ ] `{f}` {prs(f)}".rstrip() for f in sorted(new)] or ["_none_"]
    L+=["","### Substantially changed (40 or more lines)"]
    big=[(n,f) for n,f in sorted(rows,reverse=True) if f not in added and n>=40]
    L+= [f"- [ ] `{f}` ({n} lines) {prs(f)}".rstrip() for n,f in big] or ["_none_"]
    small=[(n,f) for n,f in sorted(rows,reverse=True) if f not in added and n<40]
    if small:
        L+=["","<details><summary>Smaller edits (under 40 lines), for reference</summary>",""]
        L+=[f"- `{f}` ({n} lines) {prs(f)}".rstrip() for n,f in small]
        L+=["","</details>"]
    L+=["","🤖 Generated with [Claude Code](https://claude.com/claude-code)"]
    open(f'{S}/{r}-issue.md','w').write('\n'.join(L)+'\n')
    print(r, base, 'new',len(new),'big',len(big),'small',len(small))
