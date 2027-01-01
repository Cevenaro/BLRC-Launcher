"""Plays through Localhost without the game: login, profile, loadout, store, and the servers of a node on this PC.

    python test_local_main.py      with the Python of the package, or any Python that finds `blr` and its libraries
"""
import asyncio
import json
import subprocess
import sys
import tempfile
import time
import unittest
from pathlib import Path

from blr.nodes.handshake import LABEL
from blr.protocol import decode_all, encode
from blr.protocol.types import MessageType as M
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
from cryptography.hazmat.primitives.serialization import Encoding, PublicFormat
from websockets.asyncio.client import connect

import local_main
from local_main import GAME_ADDRESS, NODE_ADDRESS

AUTH, ITEM, SUPER, SOCIAL = range(9000, 9004)


class Client:
    """One connection of BLR.exe."""

    def __init__(self, port: int):
        self.port, self.buffer, self.messages = port, bytearray(), []

    async def open(self) -> "Client":
        self.reader, self.writer = await asyncio.open_connection(GAME_ADDRESS, self.port)
        await self.ask(M.Hello, b"B7r!")
        return self

    async def ask(self, kind: M, body: bytes | str = b"") -> bytes:
        self.writer.write(encode(kind, body))
        while True:
            for i, message in enumerate(self.messages):
                if message.type == kind:
                    return self.messages.pop(i).raw
            self.buffer += await asyncio.wait_for(self.reader.read(65536), 30)
            if self.buffer.endswith(b">>"):     # decoding a part of a long message is slow
                self.messages += decode_all(self.buffer)

    def close(self) -> None:
        self.writer.close()


class LocalMainTest(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self) -> None:
        folder = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(folder.cleanup)
        self.data = Path(folder.name) / "data"
        self.start()
        await self.wait_for_port()

    def start(self) -> None:
        self.server = subprocess.Popen([sys.executable, local_main.__file__, str(self.data)], stdin=subprocess.PIPE,
                                       stdout=subprocess.DEVNULL)
        self.addCleanup(self.stop, self.server)

    @staticmethod
    def stop(server: subprocess.Popen) -> None:
        server.kill()
        server.wait()
        server.stdin.close()

    async def wait_for_port(self) -> None:
        for _ in range(200):
            try:
                _, writer = await asyncio.open_connection(NODE_ADDRESS, 9010)
                writer.close()
                return
            except OSError:
                self.assertIsNone(self.server.poll(), "the server ended")
                await asyncio.sleep(0.1)
        self.fail("the server does not answer")

    async def open(self, port: int) -> Client:
        client = await Client(port).open()
        self.addCleanup(client.close)
        return client

    async def login(self, name: str, password: str) -> tuple[str, Client]:
        auth = await self.open(AUTH)
        fields = (await auth.ask(M.Login, f"{name}:{password}::v1.40:0:INT")).decode().split(":")
        self.assertEqual("T", fields[0], fields)
        return fields[3], auth

    async def role(self, port: int, user: str) -> Client:
        client = await self.open(port)
        self.assertEqual(b"T", await client.ask(M.Login, f"{user}:Agent:True"))
        return client

    async def test_menus(self) -> None:
        user, _ = await self.login("anyone", "a password")
        item = await self.role(ITEM, user)
        self.assertEqual(f"T:{user}:0".encode(), await item.ask(M.PlayerNameValidate, f"{user}:Agent"))
        self.assertEqual(b"T:Agent:F", await item.ask(M.CreateCharacter, f"{user}:Agent:F"))
        self.assertGreater((await item.ask(M.QueryInventory, f"{user}:T")).count(b"<"), 1000)
        for kind in (M.QueryStoreUser, M.QueryAllFunds, M.QuerySkills, M.OfferQuery, M.MailQueryUser):
            self.assertEqual(b"T", (await item.ask(kind, user))[:1], kind.name)

        # The loadouts and what is customised on them are in the profile blob.
        loadout = bytes(range(256)) * 8
        self.assertEqual(b"T", await item.ask(M.WriteProfile, f"{user}:3:4:".encode() + loadout))

        await self.role(SOCIAL, user)
        self.assertEqual(b"T", await (await self.role(SUPER, user)).ask(M.QueryServers, "*"))

        # The launcher is gone or wants it to stop: it ends, also with a player on it.
        self.server.stdin.close()
        started = time.monotonic()
        self.assertEqual(0, await asyncio.to_thread(self.server.wait, 20))
        self.assertLess(time.monotonic() - started, 2.5, "the launcher ends it by force after 3 seconds")
        self.assertNotIn("a password", "".join(f.read_text("utf-8") for f in self.data.rglob("*.*")))

        self.start()
        await self.wait_for_port()
        again, _ = await self.login("anyone", "forgotten")
        self.assertEqual(user, again)
        profile = await (await self.role(ITEM, user)).ask(M.QueryProfile, user)
        self.assertTrue(profile.startswith(b"T:Agent:"), profile[:40])
        self.assertTrue(profile.endswith(loadout))

    async def test_servers_of_a_node_on_this_pc(self) -> None:
        user, _ = await self.login("anyone", "")
        item = await self.role(ITEM, user)
        await item.ask(M.CreateCharacter, f"{user}:Agent:F")
        browser = await self.role(SUPER, user)

        key = Ed25519PrivateKey.generate()
        async with connect(f"ws://{NODE_ADDRESS}:9010/node") as node:
            nonce = json.loads(await node.recv())["nonce"]
            servers = [{"key": "a", "port": 7777, "name": "Stock", "map": "HeloDeck", "mode": "TDM", "max_players": 16},
                       {"key": "b", "port": 7778, "name": "Mine", "map": "MyTestMap", "mode": "TDM", "max_players": 16}]
            await node.send(json.dumps({
                "type": "hello", "pubkey": key.public_key().public_bytes(Encoding.Raw, PublicFormat.Raw).hex(),
                "signature": key.sign(LABEL + b"\n" + nonce.encode()).hex(), "name": "My PC", "protocol": 6,
                "public_host": "203.0.113.7", "version": "1", "data_source": "shim", "servers": servers}))
            welcome = json.loads(await node.recv())
            self.assertEqual(("welcome", True), (welcome["type"], welcome["local"]), welcome)

            rows = (await browser.ask(M.QueryServers, "*")).decode()
            self.assertIn(":127.0.0.1:7777:0:16:false:My PC:", rows)
            self.assertIn(":127.0.0.1:7778:", rows)
            self.assertIn("ServerName=Mine (MyTestMap)", rows)
            self.assertNotIn("203.0.113.7", rows)

            await node.send(json.dumps({"type": "ticket_request", "req": 1, "user_id": int(user), "key": "b"}))
            ticket = json.loads(await node.recv())
            self.assertTrue(ticket["ok"] and ticket["inventory"])
        for _ in range(20):
            if await browser.ask(M.QueryServers, "*") == b"T":
                return
            await asyncio.sleep(0.1)
        self.fail("the servers of a node that is gone are still listed")


if __name__ == "__main__":
    unittest.main()
