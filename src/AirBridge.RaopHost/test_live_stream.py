import asyncio
import inspect
import os
import random
import struct
import sys
import threading
import time
import unittest
import uuid
from types import SimpleNamespace
from unittest.mock import AsyncMock, Mock, patch

import pyatv.protocols.raop as raop
from pyatv.const import Protocol
from pyatv.core.facade import FacadeStream
from pyatv.protocols.airplay.auth import hap_transient
from pyatv.protocols.airplay.utils import pct_to_dbfs
from pyatv.protocols.raop.audio_source import AudioSource, _to_audio_samples
from pyatv.protocols.raop.stream_client import StreamClient
from pyatv.settings import Settings

if sys.platform == "win32":
    import _winapi

from live_stream import (
    DiagnosticToneSource,
    LivePcmSource,
    install_pyatv_adapter,
    pcm_s16be_to_uncompressed_alac,
    s16le_to_airplay,
    stream_with_initial_volume,
)


class LivePcmSourceTests(unittest.TestCase):
    def test_format_is_canonical(self):
        source = LivePcmSource("unused")
        self.assertEqual(44100, source.sample_rate)
        self.assertEqual(2, source.channels)
        self.assertEqual(2, source.sample_size)
        self.assertEqual(0, source.duration)

    def test_adapter_accepts_pre_normalized_audio_sources(self):
        install_pyatv_adapter()
        source = LivePcmSource("unused")
        opened = asyncio.run(raop.open_source(source, 44100, 2, 2))
        self.assertIs(source, opened)

    def test_volume_adapter_preserves_facade_call_signature(self):
        install_pyatv_adapter()
        parameters = inspect.signature(raop.RaopAudio.set_volume).parameters
        self.assertIn("output_device", parameters)
        self.assertIsNone(parameters["output_device"].default)

    def test_adapter_names_sender_in_mac_approval_prompt(self):
        install_pyatv_adapter()
        self.assertEqual("AirBridge", hap_transient._AIRPLAY_HEADERS["X-Apple-Client-Name"])

    def test_packet_backlog_keeps_pyatv_eviction_and_errors(self):
        from pyatv.protocols.raop.fifo import PacketFifo

        install_pyatv_adapter()
        backlog = PacketFifo(3)
        for seq in (65534, 65535, 0, 1):  # RTP sequence numbers wrap
            backlog[seq] = bytes([seq % 256])
        self.assertEqual([65535, 0, 1], list(backlog))
        self.assertEqual(b"", backlog[1])
        self.assertNotIn(65534, backlog)
        with self.assertRaises(ValueError):
            backlog[0] = b"again"
        with self.assertRaises(TypeError):
            backlog["0"] = b"bad"
        self.assertEqual(3, len(backlog))

    def test_s16le_is_converted_to_raop_byte_order(self):
        # -32768, -1, 0, 1, 32767 encoded as little-endian signed 16-bit.
        little_endian = bytes.fromhex("0080 ffff 0000 0100 ff7f")
        self.assertEqual(bytes.fromhex("8000 ffff 0000 0001 7fff"), s16le_to_airplay(little_endian))
        self.assertEqual(_to_audio_samples(little_endian), s16le_to_airplay(little_endian))

    def test_rejects_partial_sample(self):
        with self.assertRaises(ValueError):
            s16le_to_airplay(b"\x01")

    def test_uncompressed_alac_wrapper_matches_reference_bitstream(self):
        rng = random.Random(1408)
        edge_samples = bytes.fromhex("0000 7fff 8000 ffff 1234 abcd")
        for pcm in (b"", edge_samples, bytes(1408), b"\xff" * 1408, rng.randbytes(1408), rng.randbytes(4)):
            with self.subTest(length=len(pcm), first=pcm[:4].hex()):
                self.assertEqual(self._reference_uncompressed_alac(pcm), pcm_s16be_to_uncompressed_alac(pcm))

    def test_uncompressed_alac_rejects_partial_stereo_frame(self):
        with self.assertRaises(ValueError):
            pcm_s16be_to_uncompressed_alac(b"\x00\x01")

    def test_realtime_alac_fast_path_matches_airplayv2_wire_packet(self):
        from pyatv.protocols.raop.packets import AudioPacketHeader
        from pyatv.protocols.raop.protocols import StreamContext
        from pyatv.protocols.raop.protocols.airplayv2 import AirPlayV2
        from pyatv.support.chacha20 import Chacha20Cipher8byteNonce
        from live_stream import _PipeReadProtocol

        install_pyatv_adapter()
        key = bytes(range(32))
        rng = random.Random(2026)
        raw_blocks = [rng.randbytes(3528) for _ in range(4)]

        async def run():
            # Fast path via LivePcmSource + _PipeReadProtocol + direct ChaCha20
            proto = _PipeReadProtocol()
            proto.connection_made(SimpleNamespace(pause_reading=lambda: None, resume_reading=lambda: None))
            source = LivePcmSource("unused")
            source._reader = proto
            ctx_fast = StreamContext()
            ctx_fast.sample_rate, ctx_fast.channels, ctx_fast.bytes_per_channel = 44100, 2, 2
            ctx_fast.rtpseq, ctx_fast.head_ts = 65534, 1000
            rtsp = SimpleNamespace(session_id=0x12345678)
            ap2_fast = AirPlayV2(ctx_fast, rtsp)
            ap2_fast._cipher = Chacha20Cipher8byteNonce(key, key)
            client_fast = StreamClient(rtsp, ctx_fast, ap2_fast, Settings())
            sent_fast = []
            udp_fast = SimpleNamespace(sendto=lambda data, addr=None: sent_fast.append(data))

            # Reference path via standard AirPlayV2.send_audio_packet + s16le_to_airplay + ALAC
            ctx_ref = StreamContext()
            ctx_ref.sample_rate, ctx_ref.channels, ctx_ref.bytes_per_channel = 44100, 2, 2
            ctx_ref.rtpseq, ctx_ref.head_ts = 65534, 1000
            ap2_ref = AirPlayV2(ctx_ref, rtsp)
            ap2_ref._cipher = Chacha20Cipher8byteNonce(key, key)
            sent_ref = []
            udp_ref = SimpleNamespace(sendto=lambda data, addr=None: sent_ref.append(data))

            stream_bytes = b"".join(raw_blocks)
            for block in raw_blocks:
                proto.data_received(block)
                while len(proto.buffer) >= 1408:
                    first = len(sent_fast) == 0
                    sent_frames = await StreamClient._send_packet(client_fast, source, first, udp_fast)
                    self.assertEqual(352, sent_frames)

            for index in range(len(sent_fast)):
                chunk = stream_bytes[index * 1408:(index + 1) * 1408]
                header = AudioPacketHeader.encode(
                    0x80, 0xE0 if index == 0 else 0x60, ctx_ref.rtpseq, ctx_ref.rtptime, rtsp.session_id
                )
                payload = self._reference_uncompressed_alac(s16le_to_airplay(chunk))
                await ap2_ref.send_audio_packet(udp_ref, header, payload)
                ctx_ref.rtpseq = (ctx_ref.rtpseq + 1) % (2**16)
                ctx_ref.head_ts += 352

            self.assertEqual(len(sent_ref), len(sent_fast))
            self.assertEqual(sent_ref, sent_fast)
            self.assertEqual(ctx_ref.rtpseq, ctx_fast.rtpseq)
            self.assertEqual(ctx_ref.head_ts, ctx_fast.head_ts)
            self.assertEqual(ap2_ref._cipher._out_counter, ap2_fast._cipher._out_counter)

        asyncio.run(run())

    def test_diagnostic_tone_emits_airplay_ordered_stereo_samples(self):
        source = DiagnosticToneSource(0.1)
        frames = asyncio.run(source.readframes(32))
        left = struct.unpack_from(">h", frames, 4)[0]
        right = struct.unpack_from(">h", frames, 6)[0]
        self.assertEqual(left, right)
        self.assertNotEqual(left, 0)

    @staticmethod
    def _reference_uncompressed_alac(pcm):
        bits = []
        for value, count in ((1, 3), (0, 4), (0, 8), (0, 4), (0, 1), (0, 2), (1, 1)):
            bits.extend((value >> shift) & 1 for shift in range(count - 1, -1, -1))
        for value in pcm:
            bits.extend((value >> shift) & 1 for shift in range(7, -1, -1))
        bits.extend((1, 1, 1))
        output = bytearray((len(bits) + 7) // 8)
        for index, bit in enumerate(bits):
            output[index // 8] |= bit << (7 - index % 8)
        return bytes(output)


@unittest.skipUnless(sys.platform == "win32", "named pipes require Windows")
class LivePcmSourcePipeTests(unittest.IsolatedAsyncioTestCase):
    """Uses a real outbound-only byte pipe, as created by PipeAudioServer."""

    PIPE_ACCESS_OUTBOUND = 0x00000002

    def _create_server(self):
        name = f"AirBridge.Test.{os.getpid()}.{uuid.uuid4().hex}"
        handle = _winapi.CreateNamedPipe(
            rf"\\.\pipe\{name}", self.PIPE_ACCESS_OUTBOUND, 0, 1, 14112, 14112, 0, _winapi.NULL
        )
        return name, handle

    async def test_reads_exact_packets_then_reports_eof_once(self):
        name, handle = self._create_server()
        payload = bytes(range(256)) * 50
        connected = threading.Event()

        def serve():
            _winapi.ConnectNamedPipe(handle, _winapi.NULL)
            connected.set()
            # Several writes that do not line up with the 1,408-byte packet size.
            for start in range(0, len(payload), 3000):
                _winapi.WriteFile(handle, payload[start:start + 3000])
            _winapi.CloseHandle(handle)

        server = threading.Thread(target=serve, daemon=True)
        server.start()
        source = await LivePcmSource(name).open()
        packets = []
        while frames := await asyncio.wait_for(source.readframes(352), 5):
            packets.append(frames)
        server.join(5)

        self.assertEqual([1408] * 9 + [128], [len(packet) for packet in packets])
        self.assertEqual(s16le_to_airplay(payload), b"".join(packets))
        self.assertEqual(b"", await source.readframes(352))
        await source.close()

    async def test_close_releases_a_pending_read(self):
        name, handle = self._create_server()
        server = threading.Thread(target=_winapi.ConnectNamedPipe, args=(handle, _winapi.NULL), daemon=True)
        server.start()
        try:
            source = await LivePcmSource(name).open()
            pending = asyncio.create_task(source.readframes(352))
            await asyncio.sleep(0.05)
            self.assertFalse(pending.done())
            await source.close()
            self.assertEqual(b"", await asyncio.wait_for(pending, 5))
        finally:
            server.join(5)
            _winapi.CloseHandle(handle)

    async def test_reader_pauses_at_high_water_and_resumes_after_consumption(self):
        name, handle = self._create_server()
        block = bytes(3528)
        server = threading.Thread(
            target=lambda: (_winapi.ConnectNamedPipe(handle, _winapi.NULL), [_winapi.WriteFile(handle, block) for _ in range(6)]),
            daemon=True,
        )
        server.start()
        try:
            source = await LivePcmSource(name).open()
            reader = source._reader
            for _ in range(100):
                if reader._paused:
                    break
                await asyncio.sleep(0.01)
            self.assertTrue(reader._paused)
            for _ in range(15):
                self.assertEqual(1408, len(await asyncio.wait_for(source.readframes(352), 5)))
            self.assertFalse(reader._paused)
            await source.close()
        finally:
            server.join(5)
            _winapi.CloseHandle(handle)

    async def test_read_larger_than_high_water_completes(self):
        name, handle = self._create_server()
        block = bytes(range(256)) * 14  # 3,584 bytes per write
        writes = 4

        def serve():
            _winapi.ConnectNamedPipe(handle, _winapi.NULL)
            # Separate writes so the reader fills past the high-water mark
            # before the request can be satisfied.
            for _ in range(writes):
                _winapi.WriteFile(handle, block)
                time.sleep(0.05)

        server = threading.Thread(target=serve, daemon=True)
        server.start()
        try:
            source = await LivePcmSource(name).open()
            frames = await asyncio.wait_for(source.readframes(len(block) * writes // 4), 5)
            self.assertEqual(s16le_to_airplay(block * writes), frames)
            await source.close()
        finally:
            server.join(5)
            _winapi.CloseHandle(handle)


class InitialVolumeTests(unittest.IsolatedAsyncioTestCase):
    async def test_facade_volume_and_readiness_follow_record_and_volume_response(self):
        install_pyatv_adapter()
        for requested, expected in ((14, 14), (0, 0.01), (-20, 0.01), (120, 100)):
            with self.subTest(initial_volume=requested):
                events = []
                record_started = asyncio.Event()
                release_record = asyncio.Event()
                volume_started = asyncio.Event()
                release_volume = asyncio.Event()
                ready = asyncio.Event()

                async def record():
                    record_started.set()
                    await release_record.wait()
                    events.append("RECORD")

                async def set_parameter(parameter, value):
                    self.assertEqual("volume", parameter)
                    events.append(("SET_VOLUME", float(value)))
                    volume_started.set()
                    await release_volume.wait()

                core = SimpleNamespace(
                    service=SimpleNamespace(credentials=None, password=None, properties={}),
                    takeover=Mock(return_value=Mock()),
                )
                manager = raop.RaopPlaybackManager(core)
                rtsp = SimpleNamespace(
                    connection=SimpleNamespace(remote_ip="127.0.0.1"),
                    record=AsyncMock(side_effect=record),
                    flush=AsyncMock(),
                    set_parameter=AsyncMock(side_effect=set_parameter),
                    teardown=AsyncMock(),
                )
                protocol = SimpleNamespace(start_feedback=AsyncMock(), teardown=Mock())
                client = StreamClient(rtsp, manager.context, protocol, Settings())
                client.control_client = Mock()
                client.timing_server = Mock()
                client.initialize = AsyncMock()
                client._stream_data = AsyncMock()
                # A receiver-advertised volume must not override the requested level.
                client.info["initialVolume"] = -12.0
                manager._stream_client = client
                manager._rtsp = rtsp
                audio = raop.RaopAudio(manager, Mock())
                low_level_stream = raop.RaopStream(core, Mock(), audio, manager)
                facade = FacadeStream(Mock())
                facade.register(low_level_stream, Protocol.RAOP)

                # Keep the real facade, RAOP stream and volume methods; stub UDP
                # creation and PCM delivery so no receiver or network is required.
                with patch.object(client.loop, "create_datagram_endpoint", new=AsyncMock(return_value=(Mock(), None))):
                    playback = asyncio.create_task(stream_with_initial_volume(
                        facade, DiagnosticToneSource(0.01), requested, ready
                    ))
                    try:
                        await asyncio.wait_for(record_started.wait(), timeout=1)
                        self.assertFalse(ready.is_set())
                        self.assertEqual([], events)
                        self.assertAlmostEqual(pct_to_dbfs(expected), manager.context.volume)

                        release_record.set()
                        await asyncio.wait_for(volume_started.wait(), timeout=1)
                        self.assertFalse(ready.is_set())
                        self.assertEqual("RECORD", events[0])
                        self.assertEqual("SET_VOLUME", events[1][0])
                        self.assertAlmostEqual(pct_to_dbfs(expected), events[1][1])

                        release_volume.set()
                        await asyncio.wait_for(playback, timeout=1)
                        self.assertTrue(ready.is_set())
                    finally:
                        playback.cancel()
                        await asyncio.gather(playback, return_exceptions=True)


if __name__ == "__main__":
    unittest.main()
