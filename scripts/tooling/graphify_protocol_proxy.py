#!/usr/bin/env python3
"""Local MCP stdio proxy that pins the handshake to protocol 2025-06-18.

DSH negotiates MCP 2026-07-28 and rejects Graphify Cloud tool results that do
not carry the modern `resultType` field. This proxy speaks the 2025-06-18
handshake to DSH and relays tool calls to `mcp-remote`, which owns OAuth and
the Cloud connection.
"""

from __future__ import annotations

import argparse
import asyncio
import json
import os
import sys
from pathlib import Path
from typing import Any

PROTOCOL_VERSION = "2025-06-18"
DEFAULT_URL = "https://api.graphify.com/mcp"
DEFAULT_LOG = Path(r"E:\PrintWork\.tooling\logs\graphify-protocol-proxy.log")


def log(message: str) -> None:
    DEFAULT_LOG.parent.mkdir(parents=True, exist_ok=True)
    with DEFAULT_LOG.open("a", encoding="utf-8") as handle:
        handle.write(message.rstrip() + "\n")


def find_mcp_remote_proxy() -> Path:
    local = Path(os.environ.get("LOCALAPPDATA", "")) / "npm-cache" / "_npx"
    matches = list(local.rglob("mcp-remote/dist/proxy.js"))
    if not matches:
        raise FileNotFoundError(f"mcp-remote proxy not found under {local}")
    return matches[0]


class Proxy:
    def __init__(self, node: Path, upstream: Path, url: str) -> None:
        self.node = node
        self.upstream_script = upstream
        self.url = url
        self.proc: asyncio.subprocess.Process | None = None
        self.pending: dict[int, asyncio.Future[dict[str, Any]]] = {}
        self.next_id = 1
        self.write_lock = asyncio.Lock()
        self.stdout_lock = asyncio.Lock()
        self.tools: list[dict[str, Any]] = []
        self.reader_task: asyncio.Task[None] | None = None
        self.client_protocol = PROTOCOL_VERSION

    async def start(self) -> None:
        env = os.environ.copy()
        env["PATH"] = r"C:\Program Files\nodejs;" + env.get("PATH", "")
        env.setdefault("USERPROFILE", r"C:\Users\halal")
        env.setdefault("APPDATA", str(Path(env["USERPROFILE"]) / "AppData" / "Roaming"))
        env.setdefault("LOCALAPPDATA", str(Path(env["USERPROFILE"]) / "AppData" / "Local"))
        log(f"start upstream={self.upstream_script} url={self.url}")
        self.proc = await asyncio.create_subprocess_exec(
            str(self.node),
            str(self.upstream_script),
            self.url,
            stdin=asyncio.subprocess.PIPE,
            stdout=asyncio.subprocess.PIPE,
            stderr=asyncio.subprocess.DEVNULL,
            env=env,
            cwd=r"E:\PrintWork",
        )
        self.reader_task = asyncio.create_task(self._read_upstream())

    async def _send_upstream(self, message: dict[str, Any]) -> None:
        assert self.proc is not None and self.proc.stdin is not None
        data = (json.dumps(message, ensure_ascii=False) + "\n").encode("utf-8")
        async with self.write_lock:
            self.proc.stdin.write(data)
            await self.proc.stdin.drain()

    async def _read_upstream(self) -> None:
        assert self.proc is not None and self.proc.stdout is not None
        while True:
            line = await self.proc.stdout.readline()
            if not line:
                log("upstream stdout closed")
                return
            try:
                payload = json.loads(line)
            except ValueError:
                log(f"upstream non-json: {line[:300]!r}")
                continue
            request_id = payload.get("id")
            if request_id in self.pending:
                future = self.pending.pop(request_id)
                if not future.done():
                    future.set_result(payload)
            else:
                log(f"upstream notification: {str(payload)[:300]}")

    async def request(self, method: str, params: dict[str, Any] | None = None) -> dict[str, Any]:
        request_id = self.next_id
        self.next_id += 1
        future: asyncio.Future[dict[str, Any]] = asyncio.get_running_loop().create_future()
        self.pending[request_id] = future
        message: dict[str, Any] = {"jsonrpc": "2.0", "id": request_id, "method": method}
        if params is not None:
            message["params"] = params
        await self._send_upstream(message)
        return await future

    async def initialize(self) -> None:
        response = await self.request(
            "initialize",
            {
                "protocolVersion": PROTOCOL_VERSION,
                "capabilities": {},
                "clientInfo": {"name": "graphify-protocol-proxy", "version": "0.1.0"},
            },
        )
        if "error" in response:
            raise RuntimeError(f"upstream initialize failed: {response['error']}")
        negotiated = (response.get("result") or {}).get("protocolVersion")
        log(f"upstream negotiated={negotiated}")
        await self._send_upstream({"jsonrpc": "2.0", "method": "notifications/initialized"})
        response = await self.request("tools/list", {})
        if "error" in response:
            raise RuntimeError(f"upstream tools/list failed: {response['error']}")
        self.tools = (response.get("result") or {}).get("tools") or []
        log(f"upstream tools={len(self.tools)}")

    async def write_client(self, message: dict[str, Any]) -> None:
        async with self.stdout_lock:
            sys.stdout.write(json.dumps(message, ensure_ascii=False) + "\n")
            sys.stdout.flush()

    async def handle(self, message: dict[str, Any]) -> None:
        method = message.get("method")
        request_id = message.get("id")
        if request_id is None:
            return
        if method == "initialize":
            requested = (message.get("params") or {}).get("protocolVersion")
            if requested in {"2024-11-05", "2025-03-26", "2025-06-18"}:
                self.client_protocol = requested
            await self.write_client(
                {
                    "jsonrpc": "2.0",
                    "id": request_id,
                    "result": {
                        "protocolVersion": self.client_protocol,
                        "capabilities": {"tools": {"listChanged": False}},
                        "serverInfo": {"name": "graphify-protocol-proxy", "version": "0.1.0"},
                    },
                }
            )
            return
        if method == "server/discover":
            await self.write_client(
                {
                    "jsonrpc": "2.0",
                    "id": request_id,
                    "error": {"code": -32601, "message": "server/discover is not supported"},
                }
            )
            return
        if method == "tools/list":
            await self.write_client(
                {"jsonrpc": "2.0", "id": request_id, "result": {"tools": self.tools}}
            )
            return
        if method == "tools/call":
            upstream = await self.request("tools/call", message.get("params") or {})
            if "error" in upstream:
                await self.write_client(
                    {"jsonrpc": "2.0", "id": request_id, "error": upstream["error"]}
                )
            else:
                await self.write_client(
                    {
                        "jsonrpc": "2.0",
                        "id": request_id,
                        "result": upstream.get("result") or {},
                    }
                )
            return
        if method == "ping":
            result: dict[str, Any] = {}
        elif method == "resources/list":
            result = {"resources": []}
        elif method == "resources/templates/list":
            result = {"resourceTemplates": []}
        elif method == "prompts/list":
            result = {"prompts": []}
        elif method == "logging/setLevel":
            result = {}
        else:
            await self.write_client(
                {
                    "jsonrpc": "2.0",
                    "id": request_id,
                    "error": {"code": -32601, "message": f"method not found: {method}"},
                }
            )
            return
        await self.write_client({"jsonrpc": "2.0", "id": request_id, "result": result})

    async def serve(self) -> None:
        while True:
            line = await asyncio.to_thread(sys.stdin.buffer.readline)
            if not line:
                return
            try:
                message = json.loads(line)
            except ValueError:
                log(f"client non-json: {line[:300]!r}")
                continue
            asyncio.create_task(self.handle(message))

    async def close(self) -> None:
        if self.proc is not None and self.proc.returncode is None:
            self.proc.terminate()
            try:
                await asyncio.wait_for(self.proc.wait(), timeout=5)
            except asyncio.TimeoutError:
                self.proc.kill()
        if self.reader_task is not None:
            self.reader_task.cancel()


async def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--node", default=r"C:\Program Files\nodejs\node.exe")
    parser.add_argument("--upstream", default="")
    parser.add_argument("--url", default=DEFAULT_URL)
    args = parser.parse_args()
    upstream = Path(args.upstream) if args.upstream else find_mcp_remote_proxy()
    proxy = Proxy(Path(args.node), upstream, args.url)
    try:
        await proxy.start()
        await proxy.initialize()
        await proxy.serve()
        return 0
    except Exception as exc:  # noqa: BLE001 - the log is the diagnostic surface
        log(f"fatal: {exc!r}")
        return 1
    finally:
        await proxy.close()


if __name__ == "__main__":
    raise SystemExit(asyncio.run(main()))
