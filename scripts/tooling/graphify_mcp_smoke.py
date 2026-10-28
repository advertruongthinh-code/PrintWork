from __future__ import annotations

import argparse
import asyncio
from pathlib import Path

from mcp import ClientSession, StdioServerParameters
from mcp.client.stdio import stdio_client


async def run(launcher: Path) -> None:
    server = StdioServerParameters(
        command="pwsh",
        args=["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(launcher), "graphify"],
    )
    async with stdio_client(server) as (read, write):
        async with ClientSession(read, write) as session:
            await session.initialize()
            tools = await session.list_tools()
            names = {tool.name for tool in tools.tools}
            if "graph_stats" not in names:
                raise RuntimeError(f"graph_stats missing from local Graphify MCP tools: {sorted(names)}")
            print(f"initialized graphify; tools={len(names)}")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--launcher", type=Path, required=True)
    args = parser.parse_args()
    asyncio.run(run(args.launcher))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
