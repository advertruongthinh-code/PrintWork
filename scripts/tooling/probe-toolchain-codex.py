"""Check which skills Codex loads inside and outside the project. Run from the main checkout; see update-toolchain.ps1."""
import json, os, pathlib, shutil, subprocess

def rpc(process, method, payload, id):
    request = {'method': method, 'params': payload}
    if id is not None:
        request['id'] = id
    process.stdin.write(json.dumps(request) + '\n')
    process.stdin.flush()
    if id is not None:
        for line in process.stdout:
            reply = json.loads(line)
            if reply.get('id') == id:
                return reply.get('result', reply.get('error'))
        raise RuntimeError('Codex app-server stopped')

root = pathlib.Path.cwd()
outer = pathlib.Path(os.environ['TEMP'])
with open(root / '.dev/codex-toolchain/codex-probe.log', 'w', encoding='utf-8') as log:
    p = subprocess.Popen([shutil.which('codex'), 'app-server'], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=log, cwd=outer, text=True, encoding='utf-8')
    try:
        rpc(p,'initialize',{'clientInfo':{'name':'printwork_scope_probe','version':'1.0.0'}},1)
        rpc(p,'initialized',{},None)
        result = rpc(p,'skills/list',{'cwds':[str(root),str(outer)],'forceReload':True},2)
        for entry in result['data']:
            paths = [(s.get('name'),s.get('scope'),s.get('path')) for s in entry['skills'] if s.get('enabled', True)]
            by_scope = {}
            for _,scope,_ in paths:
                by_scope[scope] = by_scope.get(scope,0)+1
            if pathlib.Path(entry['cwd']) == root:
                expected_project_skills = {'egm-review','test-driven-development','ponytail','i-have-adhd','caveman','graphify','impeccable'}
                discovered = {n.rsplit(':',1)[-1] for n,scope,_ in paths if scope == 'repo'}
                assert expected_project_skills <= discovered, expected_project_skills - discovered
                project_names = discovered
            else:
                # Owner rule: what the project provides must not exist again at user scope. Codex's own bundled plugins are fine.
                leaked = [(n,path) for n,_,path in paths if 'printwork-local' in str(path) or 'codex-toolchain' in str(path) or n.rsplit(':',1)[-1] in project_names]
                assert set(by_scope) <= {'system', 'user'} and not leaked, (by_scope, leaked)
            print(entry['cwd'], by_scope)
            for n,scope,path in paths:
                if n.rsplit(':',1)[-1] in ('egm-review','test-driven-development','ponytail','graphify','impeccable','ui-ux-pro-max','i-have-adhd','caveman','cloudflare-one'):
                    print(n,scope,path)
    finally:
        p.terminate()
        p.wait(timeout=15)
