"""Local provider switcher. No backups and no inference requests."""
import argparse
import json
import os
from pathlib import Path
import re
import sys
import tomllib
import urllib.request


def dump(value):
    return json.dumps(value, ensure_ascii=False)


def load_json(path):
    return json.loads(path.read_text(encoding='utf-8-sig')) if path.exists() else {}


def write_json(path, value):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(dump(value) + '\n', encoding='utf-8')


def models(provider, app):
    name = 'KIE_API_KEY' if provider == 'kie' else 'DEEPSEEK_API_KEY'
    key = os.environ.get(name)
    if not key:
        raise ValueError(f'Missing {name}; reopen PowerShell after setting it.')
    if provider == 'deepseek':
        return ['claude-sonnet-4-6', 'claude-opus-4-6'] if app == 'claude' else ['deepseek-flash', 'deepseek-v4-pro']
    prefix = 'anthropic' if app == 'claude' else 'openai'
    url = f'https://api.kie.ai/{prefix}/v1/models'
    result = []
    for _ in range(20):
        req = urllib.request.Request(url, headers={'Authorization': 'Bearer ' + key})
        with urllib.request.urlopen(req, timeout=30) as response:
            data = json.load(response)
        if app == 'codex':
            result.extend(m['slug'] for m in data.get('models', []))
            break
        result.extend(m['id'] for m in data.get('data', []))
        if not data.get('has_more'):
            break
        from urllib.parse import quote
        url = f'https://api.kie.ai/anthropic/v1/models?after_id={quote(data["last_id"], safe="")}'
    else:
        raise ValueError('Model listing exceeded pagination limit.')
    if not result:
        raise ValueError('Provider returned no usable models; configuration unchanged.')
    return list(dict.fromkeys(result))


ROOT_KEYS = {'model', 'model_provider', 'model_reasoning_effort', 'model_catalog_json',
             'forced_login_method', 'preferred_auth_method', 'web_search'}


def codex_text(text, provider, action, model, catalog):
    original = tomllib.loads(text)
    owned = 'pw_switch_' + provider
    if original.get('profile'):
        raise ValueError('An active Codex profile overrides root settings; remove it manually first.')
    if action == 'restore' and original.get('model_provider') != owned:
        raise ValueError('This provider is not active; refusing to change another configuration.')
    # Only scalar root assignments are rewritten. Parsed comparison rejects ambiguous edits.
    section = re.search(r'^\s*\[', text, re.M)
    cut = section.start() if section else len(text)
    head, tail = text[:cut], text[cut:]
    for key in ROOT_KEYS:
        head = re.sub(r'^\s*' + re.escape(key) + r'\s*=.*(?:\n|$)', '', head, flags=re.M)
    updates = {}
    if action == 'install':
        updates = {'model': model, 'model_provider': owned,
                   'forced_login_method': 'api', 'web_search': 'disabled'}
        if provider == 'deepseek':
            updates['model_reasoning_effort'] = 'high'
            updates['model_catalog_json'] = str(catalog).replace('\\', '/')
    additions = ''.join(f'{key} = {dump(value)}\n' for key, value in updates.items())
    result = additions + head.rstrip() + '\n\n' + tail
    providers = original.get('model_providers', {})
    expected = json.loads(json.dumps(original))
    for key in ROOT_KEYS:
        expected.pop(key, None)
    expected.update(updates)
    if action == 'install':
        base = 'https://api.kie.ai/openai/v1' if provider == 'kie' else 'https://api.deepseek.com'
        definition = {'name': provider, 'base_url': base, 'wire_api': 'responses',
                      'env_key': 'KIE_API_KEY' if provider == 'kie' else 'DEEPSEEK_API_KEY',
                      'requires_openai_auth': False}
        if owned in providers and providers[owned] != definition:
            raise ValueError('Owned provider table was edited; refusing to overwrite it.')
        if owned not in providers:
            result += f'\n[model_providers.{owned}]\n' + ''.join(f'{k} = {dump(v)}\n' for k, v in definition.items())
            expected.setdefault('model_providers', {})[owned] = definition
    if tomllib.loads(result) != expected:
        raise ValueError('Unsupported TOML layout; configuration unchanged.')
    return result


def claude_root(local):
    packaged = list((local / 'Packages').glob('*Claude*/LocalCache/Local/Claude-3p'))
    candidates = [p for p in [local / 'Claude-3p', *packaged] if p.is_dir()]
    if len(candidates) != 1:
        raise ValueError('Cannot identify a unique Claude-3p directory; use --claude-root explicitly.')
    return candidates[0]


def claude_switch(root, provider, action, selected):
    library = root / 'configLibrary'
    meta_path = library / '_meta.json'
    meta = load_json(meta_path)
    ident = '9a337ee0-8130-4df0-80f8-' + ('000000000001' if provider == 'kie' else '000000000002')
    if action == 'restore' and meta.get('appliedId') != ident:
        raise ValueError('This provider is not active; refusing to change another configuration.')
    mode_path = root / 'claude_desktop_config.json'
    mode = load_json(mode_path)
    dev_path = root / 'developer_settings.json'
    dev = load_json(dev_path)
    if action == 'install':
        key_name = 'KIE_API_KEY' if provider == 'kie' else 'DEEPSEEK_API_KEY'
        key = os.environ.get(key_name)
        if not key:
            raise ValueError(f'Missing {key_name}.')
        profile = {'inferenceProvider': 'gateway',
                   'inferenceGatewayBaseUrl': 'https://api.kie.ai/anthropic' if provider == 'kie' else 'https://api.deepseek.com/anthropic',
                   'inferenceGatewayApiKey': ('Bearer ' if provider == 'kie' else '') + key,
                   'inferenceModels': selected}
        write_json(library / (ident + '.json'), profile)
        meta['entries'] = [e for e in meta.get('entries', []) if e.get('id') != ident]
        meta['entries'].append({'id': ident, 'name': provider, 'provider': 'gateway'})
        meta['appliedId'] = ident
        mode['deploymentMode'] = '3p'
        dev['allowDevTools'] = True
        write_json(dev_path, dev)
    else:
        meta['appliedId'] = None
        meta['entries'] = [e for e in meta.get('entries', []) if e.get('id') != ident]
        mode['deploymentMode'] = '1p'
    write_json(meta_path, meta)
    write_json(mode_path, mode)
    if action == 'restore':
        (library / (ident + '.json')).unlink(missing_ok=True)


def main():
    p = argparse.ArgumentParser()
    p.add_argument('provider', choices=['kie', 'deepseek'])
    p.add_argument('app', choices=['codex', 'claude'])
    p.add_argument('action', choices=['install', 'restore'])
    p.add_argument('--claude-root', type=Path)
    args = p.parse_args()
    selected = []
    if args.action == 'install':
        available = models(args.provider, args.app)
        for i, model in enumerate(available, 1):
            print(f'{i}. {model}')
        choice = int(input('Model number: '))
        if not 1 <= choice <= len(available):
            raise ValueError('Invalid model number.')
        selected = [available[choice - 1]]
    if args.app == 'codex':
        home = Path(os.environ.get('CODEX_HOME', str(Path.home() / '.codex')))
        path = home / 'config.toml'
        catalog = home / 'pw-deepseek-models.json'
        text = path.read_text(encoding='utf-8-sig') if path.exists() else ''
        output = codex_text(text, args.provider, args.action, selected[0] if selected else '', catalog)
        home.mkdir(parents=True, exist_ok=True)
        if args.provider == 'deepseek' and args.action == 'install':
            catalog_data = load_json(Path(__file__).with_name('deepseek-models.json'))
            if not catalog_data.get('models'):
                raise ValueError('Bundled model catalog is missing.')
            write_json(catalog, catalog_data)
        path.write_text(output, encoding='utf-8')
    else:
        root = args.claude_root or claude_root(Path(os.environ['LOCALAPPDATA']))
        claude_switch(root, args.provider, args.action, selected)
    print('Configuration written. Restart the app. No backup or inference request was made.')


if __name__ == '__main__':
    try:
        main()
    except Exception:
        # Never print provider response bodies, configuration text or credentials.
        print('Operation failed. No success is claimed; check model choice, paths, permissions and environment variables.', file=sys.stderr)
        sys.exit(1)
