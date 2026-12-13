"""Windows release gate. All mutations are in a fresh private fixture."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import sqlite3
import subprocess
import tempfile
import uuid
import zipfile

repo = Path(__file__).resolve().parents[1]
root = Path(tempfile.mkdtemp(dir=repo / 'artifacts', prefix='gate-'))
print(root, flush=True)
data, deploy, host = root/'data', root/'deploy', root/'host'
db = root/'custom.db'
settings = data/'config/settings.json'
env = {**{k:v for k,v in os.environ.items() if not k.startswith('VGC_')},
       'VGC_DATA_ROOT': str(data), 'VGC_TESTGAME_LOG_DIR': str(root/'logs')}
archive = max((repo/'release').glob('*.zip'), key=lambda p:p.stat().st_mtime)
with zipfile.ZipFile(archive) as z:
    assert z.testzip() is None
    z.extractall(root/'package')
package, = (root/'package').iterdir()
manifest = package/'SHA256SUMS.txt'
contents = manifest.read_bytes()
entries = dict(line.split('  ',1)[::-1] for line in contents.decode().splitlines())
assert set(entries) == {p.relative_to(package).as_posix() for p in package.rglob('*') if p.is_file() and p != manifest}
for rel, digest in entries.items():
    assert hashlib.sha256((package/rel).read_bytes()).hexdigest().upper() == digest
assert entries['bin/VGC.Launcher.exe'] == '5E635C3141D2D8265A05135FF502063DC702C3DA21D65E2941FC540396B98A15'
print('ZIP', len(entries), flush=True)
upgrade = ['pwsh','-NoProfile','-File',str(package/'scripts/upgrade-local.ps1'),
           '-DeployRoot', str(deploy), '-DataRoot', str(data), '-VnitePluginRoot', str(host), '-SkipRunningCheck']


def run(args, fail=False):
    proc = subprocess.run(args, cwd=root, env=env, capture_output=True, timeout=60)
    assert bool(proc.returncode) == fail, (proc.returncode,proc.stdout.decode(errors='replace')[-500:],proc.stderr.decode(errors='replace')[-900:])
    return proc.stdout


manifest.write_bytes(contents.splitlines()[0])
run(upgrade + ['-WhatIf'], True)
asset = 'plugin/lib/logs.js'
missing = package/asset
original = missing.read_bytes()
missing.unlink()
manifest.write_bytes(b''.join(line for line in contents.splitlines(True) if not line.endswith((asset+'\n').encode()) and asset.encode() not in line))
run(upgrade + ['-WhatIf'], True)
missing.write_bytes(original)
manifest.write_bytes(contents)
run(upgrade + ['-WhatIf'])
assert not any(p.exists() for p in (data,deploy,host))
source, cache = root/'source', root/'cache'
shutil.copytree(repo/'src/VniteGameCache.TestGame/bin/Release/net10.0',source)
settings.parent.mkdir(parents=True)
settings.write_text(json.dumps(dict(database_path=str(db),default_launch_mode='Direct',minimum_free_space_bytes=0)))
game = str(uuid.uuid4())
agent = str(package/'bin/VniteGameCache.Agent.exe')
run([agent,'game-upsert','--game-id',game,'--source-root',str(source),'--cache-root',str(cache),
     '--executable-path',str(source/'VniteGameCache.TestGame.exe'),'--launch-mode-override','Direct'])
run([agent,'prepare-cache','--game-id',game,'--minimum-free-space-bytes','0'])
save = cache/'save'
save.mkdir(exist_ok=True)
(save/'slot.sav').write_bytes(b'isolation')
run([agent,'save-profile-add','--game-id',game,'--source-type','Absolute','--display-name','Test','--path-template',str(save)])
con = sqlite3.connect(db)
con.execute("update games set vnite_game_id=NULL")
con.execute("delete from game_frontend_bindings")
profile, = con.execute('select save_profile_id from save_profiles').fetchone()
con.commit()
con.close()
radar = data/'save-radar'
radar.mkdir(exist_ok=True)
(radar/(game+'.options.json')).write_text(json.dumps(dict(profile_id=profile,keep=3)))
current = deploy/'dist/current'
pointer = data/'runtime/current.json'
pointer.parent.mkdir(parents=True)
old_build = '0'*64
old_pointer = json.dumps(dict(build=old_build), separators=(',', ':')).encode()
pointer.write_bytes(old_pointer)
legacy = pointer.parent/'releases'/old_build
legacy.mkdir(parents=True)
for n in range(18):
    (legacy/('legacy-%02d.dll' % n)).write_bytes(b'fixture')
trees = [host,current/'plugin',current/'bin']
for tree in trees:
    tree.mkdir(parents=True)
    (tree/'private.txt').write_bytes(b'keep')
    (tree/('VniteGameCache.Agent.exe' if tree.name=='bin' else 'index.js')).write_bytes(b'V2')
with pointer.open('rb') as lock:
    run(upgrade+['-BackupTag','rollback'],True)
assert pointer.read_bytes()==old_pointer
assert not list(current.glob('SHA256SUMS.local-*'))
assert len(list(legacy.iterdir())) == 18
for tree in trees:
    assert len(list(tree.iterdir()))==2
assert (root/'host.vgc-transaction-rollback/stage/index.js').is_file()
assert not list(root.glob('host.*/manifest.json'))
run(upgrade+['-BackupTag','success'])
for tree in trees:
    assert (tree/'private.txt').read_bytes()==b'keep'
with sqlite3.connect(deploy/'update-backups/success/database.db') as check:
    assert check.execute('select game_id from games').fetchone()==(game,)
assert len(pointer.read_bytes())==76
assert len(list(legacy.iterdir())) == 18
runtime = pointer.parent/'releases'/json.loads(pointer.read_bytes())['build']
roots = dict(bin=current/'bin', plugin=current/'plugin', host=host, runtime=runtime)
lines = (current/'SHA256SUMS.local-success.txt').read_text().splitlines()
for line in lines:
    digest, name = line.split('  ', 1)
    if name == 'current.json':
        item = pointer
    else:
        component, rel = name.split('/',1)
        item = roots[component]/rel
    assert hashlib.sha256(item.read_bytes()).hexdigest().lower() == digest.lower()
print('deployment hashes',len(lines),flush=True)
shell = data/'launchers-v2'/game/'VGC.Launcher.exe'
shell.parent.mkdir(parents=True)
shutil.copyfile(package/'bin/VGC.Launcher.exe',shell)
run([str(shell)])
snapshot, = radar.rglob('auto-*.zip')
with zipfile.ZipFile(snapshot) as z:
    assert z.read('slot.sav')==b'isolation'
print('rollback, upgrade, online backup, native wrapper snapshot OK', snapshot.name)
