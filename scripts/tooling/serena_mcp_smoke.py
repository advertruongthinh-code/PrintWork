from __future__ import annotations

import argparse
import asyncio
from pathlib import Path

from mcp import ClientSession, StdioServerParameters
from mcp.client.stdio import stdio_client


async def run(launcher: Path) -> None:
    server = StdioServerParameters(
        command="pwsh",
        args=["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(launcher), "serena"],
    )
    async with stdio_client(server) as (read, write):
        async with ClientSession(read, write) as session:
            result = await session.initialize()
            tools = await session.list_tools()
            info = getattr(result, "server_info", None) or getattr(result, "serverInfo", None)
            name = getattr(info, "name", "unknown")
            print(f"initialized {name}; tools={len(tools.tools)}")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--launcher", type=Path, required=True)
    args = parser.parse_args()
    asyncio.run(run(args.launcher))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
