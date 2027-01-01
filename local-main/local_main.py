"""The Main Server behind "Localhost" in the launcher: BLRC-Main-Server-v1.40, for this PC only.

    python local_main.py <data folder>

The launcher starts it and keeps its standard input open. When the launcher closes, it stops once nobody plays on it.
"""
import asyncio
import os
import sys
import time
from pathlib import Path

from blr import app, config, passwords
from blr.nodes import api, catalog
from blr.storage import json_store

# A Community Node on this PC answers its own game servers on ports 9000-9003 of 127.0.0.1.
GAME_ADDRESS = "127.0.1.1"
NODE_ADDRESS = "127.0.0.1"
KEPT_LOGS = 5


def local_config(data: Path) -> config.Config:
    cfg = config.Config(base_dir=data)
    cfg.bind_address = GAME_ADDRESS
    cfg.nodes.bind_address = NODE_ADDRESS
    cfg.nodes.auto_approve_onboarding = True
    cfg.auto_register = cfg.grant_all_items = True
    cfg.starting_gp = cfg.starting_zp = 1_000_000
    cfg.starting_experience = 6_615_302     # rank 50, which lifts the rank locks
    cfg.region_name = "Local"
    cfg.server_accounts = ()
    cfg.session_ip_check = False            # Windows may pick another 127.x.x.x for each connection
    cfg.log_messages = False
    cfg.database.backend = "json"
    cfg.database.json_path = "store.json"
    return cfg


async def no_password(password: str) -> str:
    return "local"


async def any_password(password: str, stored: str) -> bool:
    return True


class LocalStore(json_store.JsonStorage):
    async def bind_node_key(self, source_ip: str, pubkey: str):
        """Every node on this PC is welcome, also one that another Main Server approved."""
        return await self.create_community_node("Local node", "", NODE_ADDRESS, pubkey, "", force_enable=True)


class LocalNodes(api.NodeService):
    async def _hello(self, link, m: dict) -> None:
        send = link.send

        async def send_local(message: dict) -> None:
            # "local" makes the node report its servers with maps that are not approved too.
            await send(message | {"local": True} if message.get("type") == "welcome" else message)

        link.send = send_local
        link.node.name = str(m.get("name") or link.node.name)[:64]
        await super()._hello(link, m | {"public_host": NODE_ADDRESS})

    async def _upsert(self, link, raw: dict):
        name = str(raw.get("map", ""))
        if name and catalog.find_map(name) is None:     # the browser shows such a map as Offshore
            raw = raw | {"name": f"{raw.get('name', '')} ({name})"}
        return await super()._upsert(link, raw)


class Sessions(app.SessionRegistry):
    current: "Sessions | None" = None

    def __init__(self) -> None:
        super().__init__()
        Sessions.current = self


class Commands:
    """Takes the place of the console: the only command is `quit`."""

    def __iter__(self):
        while os.read(0, 4096):
            pass
        while Sessions.current:
            time.sleep(1)
        yield "quit"


def main() -> None:
    data = Path(sys.argv[1]).resolve()
    data.mkdir(parents=True, exist_ok=True)
    for old in sorted((data / "logs").glob("server-*.log"))[:-KEPT_LOGS]:
        old.unlink(missing_ok=True)

    config.load = lambda path: local_config(data)
    passwords.hash_password_async, passwords.verify_async = no_password, any_password
    app.create_storage = lambda cfg: LocalStore(cfg.resolve(cfg.database.json_path))
    app.NodeService, app.SessionRegistry = LocalNodes, Sessions
    sys.stdin = Commands()
    # Windows does not delete a file that is open, which tells the launcher whose Main Server answers.
    with (data / "running.lock").open("w"):
        asyncio.run(app.run(data))


if __name__ == "__main__":
    main()
