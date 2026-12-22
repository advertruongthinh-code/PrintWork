"""Start the project MCP servers (Graphify, Serena) and call them once. Run from the main checkout; see update-toolchain.ps1."""
import asyncio, json, os, pathlib, tomllib
from mcp import ClientSession, StdioServerParameters
from mcp.client.stdio import stdio_client
root = pathlib.Path.cwd()
cfg = tomllib.loads((root / '.codex/config.toml').read_text(encoding='utf-8-sig'))['mcp_servers']

async def verify(name):
    s = cfg[name]
    env = dict(os.environ)
    env.update(s.get('env', {}))
    if name == 'serena' and os.environ.get('PRINTWORK_PROBE_SERENA_HOME'):
        env['SERENA_HOME'] = os.environ['PRINTWORK_PROBE_SERENA_HOME']
    runtime = os.environ.get('PRINTWORK_PROBE_RUNTIME')
    command = pathlib.Path(runtime) / pathlib.Path(s['command']).name if runtime else s['command']
    args = list(s['args'])
    if name == 'serena' and os.environ.get('PRINTWORK_PROBE_SERENA_CONTEXT'):
        args[args.index('--context') + 1] = os.environ['PRINTWORK_PROBE_SERENA_CONTEXT']
    params = StdioServerParameters(command=str(command), args=args, env=env, cwd=s['cwd'])
    with open(root / f'.dev/codex-toolchain/{os.environ.get("PRINTWORK_PROBE_LABEL", "codex")}-{name}-probe.log', 'w', encoding='utf-8') as log:
        async with stdio_client(params, errlog=log) as (r, w):
            async with ClientSession(r, w) as session:
                await session.initialize()
                tools = {t.name:t.input_schema for t in (await session.list_tools()).tools}
                async def check(tool, args, needle):
                    result = await session.call_tool(tool,args)
                    body = str(result.content)
                    found = bool(json.loads(result.content[0].text)) if needle == 'reference-results' and not result.is_error else needle.lower() in body.lower()
                    if result.is_error or not found:
                        raise RuntimeError(f'{tool}: {body[:340]}')
                    print(f'{name}: {tool} {needle} PASS', flush=True)
                if name == 'graphify':
                    await check('query_graph', {'question':'PrintWork AppConfig','token_budget':240}, 'Graph:')
                    return
                for symbol,path in [('PrintWork.Core.Services/ApiClient','client/src/PrintWork.Core/Services/ApiClient.cs'),('AppConfig','server/src/config.rs')]:
                    await check('find_symbol', {'name_path_pattern':symbol, 'relative_path':path}, symbol)
                    props = tools['find_referencing_symbols']['properties']
                    arg = 'name_path' if 'name_path' in props else 'name_path_pattern'
                    await check('find_referencing_symbols',{arg:symbol,'relative_path':path}, 'reference-results')

async def main():
    await asyncio.wait_for(asyncio.gather(verify("graphify"), verify("serena")), timeout=180)

asyncio.run(main())
