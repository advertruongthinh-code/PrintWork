"""Offline regression checks. Never uses a real credential or app directory."""
import os
from pathlib import Path
import tempfile
import tomllib
import unittest
from unittest.mock import patch
from switch import codex_text, claude_switch, load_json


class SwitchTests(unittest.TestCase):
    def test_codex_preserves_other_providers_and_mcp(self):
        source = 'model = "old"\nmodel_provider = "old"\n[mcp_servers.local]\ncommand = "local.exe"\n[model_providers.old]\nname = "Old"\n'
        for provider in ['kie', 'deepseek']:
            installed = codex_text(source, provider, 'install', 'example', Path('catalog.json'))
            again = codex_text(installed, provider, 'install', 'example', Path('catalog.json'))
            self.assertEqual(tomllib.loads(installed), tomllib.loads(again))
            restored = tomllib.loads(codex_text(installed, provider, 'restore', '', Path('catalog.json')))
            self.assertNotIn('model_provider', restored)
            self.assertNotIn('forced_login_method', restored)
            self.assertEqual(restored['mcp_servers'], tomllib.loads(source)['mcp_servers'])
            self.assertEqual(restored['model_providers']['old'], {'name': 'Old'})

    def test_restore_does_not_disable_other_provider(self):
        with self.assertRaises(ValueError):
            codex_text('model_provider = "other"\n', 'kie', 'restore', '', Path('catalog.json'))

    def test_unsupported_multiline_root_is_rejected(self):
        with self.assertRaises((ValueError, tomllib.TOMLDecodeError)):
            codex_text('model = """old\nmodel"""\n', 'kie', 'install', 'example', Path('catalog.json'))

    def test_claude_install_restore_preserves_other_settings(self):
        with tempfile.TemporaryDirectory(dir=Path(__file__).parent) as directory:
            root = Path(directory)
            (root / 'claude_desktop_config.json').write_text('{"mcpServers":{"local":{"command":"example"}}}')
            with patch.dict(os.environ, {'KIE_API_KEY': 'synthetic-test-value'}):
                claude_switch(root, 'kie', 'install', ['synthetic-model'])
            self.assertEqual(load_json(root / 'claude_desktop_config.json')['deploymentMode'], '3p')
            meta = load_json(root / 'configLibrary/_meta.json')
            profile = root / 'configLibrary' / (meta['appliedId'] + '.json')
            self.assertTrue(profile.exists())
            claude_switch(root, 'kie', 'restore', [])
            self.assertFalse(profile.exists())
            self.assertIsNone(load_json(root / 'configLibrary/_meta.json')['appliedId'])
            mode = load_json(root / 'claude_desktop_config.json')
            self.assertEqual(mode['deploymentMode'], '1p')
            self.assertEqual(mode['mcpServers']['local']['command'], 'example')
            self.assertFalse(list(root.rglob('*.bak')))


if __name__ == '__main__':
    unittest.main()
