"""Narrow pyatv live-source adapter for permanently open raw PCM."""
from __future__ import annotations

import asyncio
import array
import contextvars
import math
import os
import struct
import sys

from pyatv.interface import MediaMetadata
from pyatv.protocols.raop.audio_source import AudioSource

_deferred_initial_volume: contextvars.ContextVar[float | None] = contextvars.ContextVar(
    "airbridge_deferred_initial_volume", default=None
)
_stream_ready_event: contextvars.ContextVar[asyncio.Event | None] = contextvars.ContextVar(
    "airbridge_stream_ready_event", default=None
)
_source_patch_installed = False
_volume_patch_installed = False
_stream_volume_patch_installed = False
_airplay2_alac_patch_installed = False
_packet_backlog_patch_installed = False
SENDER_NAME = "AirBridge"
_ALAC_UNCOMPRESSED_STEREO_HEADER = 0x100001  # 23 bits
_ALAC_HEADER_BYTES = b"\x10\x00\x01"
# Two little-endian int16s that byteswap to b"\x00\x10\x00\x01" (big-endian 0x100001).
_ALAC_LE_PREFIX = array.array("h", (0x0010, 0x0001))
_ALAC_END_TAG = 0b111
_ALAC_TRAILER_BITS = _ALAC_END_TAG << 6
_IS_LITTLE_ENDIAN = sys.byteorder == "little"
_AUDIO_HEADER_PACK = struct.Struct(">BBHII").pack
_NONCE_PACK = struct.Struct("<LQ").pack
_ZERO_PACKET_1408 = bytes(1408)


class _DeferVolumeUntilRecord(Exception):
    """Internal signal consumed by pyatv's stream_file fallback path."""


def s16le_to_airplay(data: bytes | bytearray | memoryview) -> bytes:
    """Convert canonical s16le PCM to the byte order pyatv's RAOP encoder expects.

    pyatv's built-in sources run every decoded buffer through its internal
    _to_audio_samples helper, which swaps 16-bit words on little-endian hosts.
    Custom AudioSource implementations must do the equivalent themselves.
    """
    if len(data) % 2:
        raise ValueError("16-bit PCM must contain a whole number of samples")
    if not _IS_LITTLE_ENDIAN or not data:
        return bytes(data) if not isinstance(data, bytes) else data
    samples = array.array("h")
    samples.frombytes(data)
    samples.byteswap()
    return samples.tobytes()


def pcm_s16be_to_uncompressed_alac(data: bytes) -> bytes:
    """Wrap one big-endian stereo PCM block in an uncompressed ALAC frame.

    AirPlay 2 realtime receivers such as Sonos expect type-96 packets to carry
    ALAC even when they accept an LPCM SETUP. This lossless ALAC form is
    packet-local, has four bytes of overhead, and needs no encoder state.
    """
    size = len(data)
    if size % 4:
        raise ValueError("Stereo 16-bit PCM must contain whole frames")

    # Prepending the 3-byte header (0x100001, 23 active bits) avoids shifting
    # it across the whole payload; one 9-bit left shift adds the 3-bit end tag
    # and 6 zero pad bits in CPython's C int implementation.
    bits = (int.from_bytes(_ALAC_HEADER_BYTES + data, "big") << 9) | _ALAC_TRAILER_BITS
    return bits.to_bytes(size + 4, "big")


# Bytes the host may hold beyond the OS pipe buffer before it stops issuing
# reads. Two 20 ms pump blocks keep sender backpressure close to the old
# blocking-read behaviour.
_PIPE_READ_HIGH_WATER = 2 * 3528


class _PipeReadProtocol(asyncio.Protocol):
    """Buffers overlapped pipe reads delivered by the event loop's proactor."""

    def __init__(self) -> None:
        self.buffer = bytearray()
        self.eof = False
        self._transport: asyncio.ReadTransport | None = None
        self._waiter: asyncio.Future[None] | None = None
        self._paused = False
        # Bytes the current read() is waiting for; the buffer may grow to this
        # size even when it is above the high-water mark.
        self._wanted = 0

    def connection_made(self, transport) -> None:
        self._transport = transport

    def data_received(self, data: bytes) -> None:
        self.buffer += data
        if not self._paused and len(self.buffer) >= max(_PIPE_READ_HIGH_WATER, self._wanted):
            self._paused = True
            self._transport.pause_reading()
        self._wake()

    def eof_received(self) -> None:
        self.eof = True
        self._wake()

    def connection_lost(self, exc: Exception | None) -> None:
        self.eof = True
        self._wake()

    def _wake(self) -> None:
        if self._waiter is not None and not self._waiter.done():
            self._waiter.set_result(None)

    def _take_uncompressed_alac(self, size: int) -> bytes:
        """Consume size buffered s16le bytes, byte-swap, and wrap as uncompressed ALAC."""
        buf = self.buffer
        samples = array.array("h", _ALAC_LE_PREFIX)
        view = memoryview(buf)
        try:
            samples.frombytes(view[:size])
        finally:
            view.release()
        del buf[:size]
        if self._paused and len(buf) < _PIPE_READ_HIGH_WATER and not self.eof:
            self._paused = False
            self._transport.resume_reading()
        samples.byteswap()
        return ((int.from_bytes(samples, "big") << 9) | _ALAC_TRAILER_BITS).to_bytes(size + 4, "big")

    def _take_airplay(self, size: int) -> bytes:
        """Consume up to size buffered bytes and byte-swap directly from the buffer."""
        buf = self.buffer
        available = len(buf)
        take = size if available >= size else available
        if not take:
            return b""
        if _IS_LITTLE_ENDIAN and take % 2 == 0:
            samples = array.array("h")
            view = memoryview(buf)
            try:
                samples.frombytes(view[:take])
            finally:
                view.release()
            del buf[:take]
            if self._paused and len(buf) < _PIPE_READ_HIGH_WATER and not self.eof:
                self._paused = False
                self._transport.resume_reading()
            samples.byteswap()
            return samples.tobytes()
        data = bytes(buf[:take])
        del buf[:take]
        if self._paused and len(buf) < _PIPE_READ_HIGH_WATER and not self.eof:
            self._paused = False
            self._transport.resume_reading()
        return s16le_to_airplay(data)

    async def read_airplay(self, size: int) -> bytes:
        """Return exactly size byte-swapped bytes, or fewer only at end of stream."""
        buf = self.buffer
        if len(buf) >= size:
            return self._take_airplay(size)
        while len(buf) < size and not self.eof:
            if self._paused:
                self._paused = False
                self._transport.resume_reading()
            self._wanted = size
            self._waiter = asyncio.get_running_loop().create_future()
            try:
                await self._waiter
            finally:
                self._waiter = None
                self._wanted = 0
        return self._take_airplay(size)

    async def read(self, size: int) -> bytes:
        """Return exactly size bytes, or fewer only at end of stream."""
        while len(self.buffer) < size and not self.eof:
            if self._paused:
                # The request is larger than the high-water mark; keep reading.
                self._paused = False
                self._transport.resume_reading()
            self._wanted = size
            self._waiter = asyncio.get_running_loop().create_future()
            try:
                await self._waiter
            finally:
                self._waiter = None
                self._wanted = 0
        data = bytes(self.buffer[:size])
        del self.buffer[:size]
        if self._paused and len(self.buffer) < _PIPE_READ_HIGH_WATER and not self.eof:
            self._paused = False
            self._transport.resume_reading()
        return data


def _open_read_only_overlapped_pipe(path: str):
    import _winapi
    from asyncio import windows_utils

    handle = _winapi.CreateFile(
        path,
        _winapi.GENERIC_READ,
        0,
        _winapi.NULL,
        _winapi.OPEN_EXISTING,
        _winapi.FILE_FLAG_OVERLAPPED,
        _winapi.NULL,
    )
    return windows_utils.PipeHandle(handle)


class LivePcmSource(AudioSource):
    """Raw s16le source that reports EOF only after an explicit close.

    The pipe is read through the event loop's IOCP proactor rather than a
    blocking read per packet on a worker thread; pyatv requests one 352-frame
    packet roughly every 8 ms per receiver.
    """

    def __init__(self, pipe_name: str, sample_rate: int = 44100, channels: int = 2):
        self._path = rf"\\.\pipe\{pipe_name}"
        self._sample_rate = sample_rate
        self._channels = channels
        self._frame_size = channels * 2
        self._closed = False
        self._transport: asyncio.ReadTransport | None = None
        self._reader: _PipeReadProtocol | None = None

    async def open(self) -> "LivePcmSource":
        pipe = await asyncio.to_thread(_open_read_only_overlapped_pipe, self._path)
        try:
            self._transport, self._reader = await asyncio.get_running_loop().connect_read_pipe(_PipeReadProtocol, pipe)
        except BaseException:
            pipe.close()
            raise
        return self

    async def readframes(self, nframes: int) -> bytes:
        reader = self._reader
        if self._closed or reader is None:
            return self.NO_FRAMES
        requested = nframes * self._frame_size
        data = await reader.read_airplay(requested)
        if len(data) < requested:
            self._closed = True
        return data

    async def close(self) -> None:
        self._closed = True
        if self._transport is not None:
            self._transport.close()
            self._transport = None
            self._reader = None

    async def get_metadata(self) -> MediaMetadata:
        return MediaMetadata(title="Live Windows audio", artist="AirBridge", album="Live route", duration=0)

    @property
    def sample_rate(self) -> int:
        return self._sample_rate

    @property
    def channels(self) -> int:
        return self._channels

    @property
    def sample_size(self) -> int:
        return 2

    @property
    def duration(self) -> int:
        return 0


class DiagnosticToneSource(AudioSource):
    """Finite in-memory tone used to validate the exact packaged RAOP host."""

    def __init__(self, seconds: float, frequency: float = 523.25):
        self._total_frames = max(1, int(seconds * 44100))
        self._frames_left = self._total_frames
        self._position = 0
        self._frequency = frequency

    async def readframes(self, nframes: int) -> bytes:
        count = min(nframes, self._frames_left)
        if count <= 0:
            return self.NO_FRAMES
        output = bytearray(count * 4)
        for index in range(count):
            fade_frames = 441
            gain = min(1.0, self._position / fade_frames, (self._total_frames - self._position) / fade_frames)
            sample = int(12000 * gain * math.sin(2 * math.pi * self._frequency * self._position / 44100))
            struct.pack_into("<hh", output, index * 4, sample, sample)
            self._position += 1
        self._frames_left -= count
        return s16le_to_airplay(bytes(output))

    async def close(self) -> None:
        self._frames_left = 0

    async def get_metadata(self) -> MediaMetadata:
        return MediaMetadata(title="AirBridge packaged-host test", artist="AirBridge", duration=self.duration)

    @property
    def sample_rate(self) -> int:
        return 44100

    @property
    def channels(self) -> int:
        return 2

    @property
    def sample_size(self) -> int:
        return 2

    @property
    def duration(self) -> int:
        return round(self._total_frames / 44100)


def install_pyatv_adapter() -> None:
    """Teach only RAOP's source-opening seam about our raw live source."""
    global _source_patch_installed, _volume_patch_installed, _stream_volume_patch_installed
    global _airplay2_alac_patch_installed, _packet_backlog_patch_installed
    import pyatv.protocols.raop as raop
    from pyatv import exceptions
    from pyatv.protocols.airplay.auth import hap_transient
    from pyatv.protocols.raop.fifo import PacketFifo
    from pyatv.protocols.raop.packets import AudioPacketHeader
    from pyatv.protocols.raop.protocols import airplayv2
    from pyatv.protocols.raop.stream_client import StreamClient
    from pyatv.support.chacha20 import Chacha20Cipher8byteNonce
    from pyatv.support.http import decode_bplist_from_body
    from pyatv.support.rtsp import FRAMES_PER_PACKET

    # macOS uses this header for the sender label in its first-use approval
    # prompt. pyatv 0.18 omits it, which produces an empty quoted device name.
    hap_transient._AIRPLAY_HEADERS["X-Apple-Client-Name"] = SENDER_NAME

    if not _packet_backlog_patch_installed:
        # pyatv keeps the last 1,000 sent packets for retransmission. Once full,
        # its insert evicted the oldest by copying every key into a list, which
        # was the costliest step of each ~8 ms packet. Dicts keep insertion
        # order, so the first key from an iterator is the same oldest packet.
        def add_packet(fifo, index: int, value) -> None:
            if not isinstance(index, int):
                raise TypeError("only int supported as key")
            items = fifo._items
            if index in items:
                raise ValueError(f"{index} already in FIFO")
            if len(items) >= fifo._upper_limit:
                del items[next(iter(items))]
            items[index] = value

        PacketFifo.__setitem__ = add_packet
        _packet_backlog_patch_installed = True

    if not _source_patch_installed:
        original_open_source = raop.open_source

        async def open_live_source(source, sample_rate: int, channels: int, sample_size: int):
            # An AudioSource already provides canonical PCM frames and metadata. Sending
            # it through miniaudio would incorrectly treat it as a finite encoded file.
            if isinstance(source, AudioSource):
                return source
            return await original_open_source(source, sample_rate, channels, sample_size)

        raop.open_source = open_live_source
        _source_patch_installed = True

    if not _volume_patch_installed:
        original_set_volume = raop.RaopAudio.set_volume

        async def defer_pre_record_volume(audio, level: float, output_device=None):
            if _deferred_initial_volume.get() is not None:
                # RaopStream catches this and forwards audio.volume into
                # StreamClient.send_audio, which applies it after RECORD.
                raise _DeferVolumeUntilRecord()
            await original_set_volume(audio, level, output_device)

        raop.RaopAudio.set_volume = defer_pre_record_volume
        _volume_patch_installed = True

    if not _stream_volume_patch_installed:
        original_stream_set_volume = StreamClient.set_volume

        async def signal_post_record_volume(stream_client, level: float):
            await original_stream_set_volume(stream_client, level)
            ready = _stream_ready_event.get()
            if ready is not None:
                ready.set()

        StreamClient.set_volume = signal_post_record_volume
        _stream_volume_patch_installed = True

    if not _airplay2_alac_patch_installed:
        original_send_packet = StreamClient._send_packet

        async def setup_realtime_alac(protocol, control_client_port: int):
            if protocol._verifier is None:
                raise exceptions.InvalidStateError("base stream not set up")

            out_key, _ = protocol._verifier.encryption_keys(
                airplayv2.EVENTS_SALT,
                airplayv2.EVENTS_WRITE_INFO,
                airplayv2.EVENTS_READ_INFO,
            )
            shared_secret = out_key[:32]
            setup_response = await protocol.rtsp.setup(body={
                "streams": [{
                    "audioFormat": 0x40000,  # ALAC/44100/16/2
                    "audioMode": "default",
                    "controlPort": control_client_port,
                    "ct": 2,  # ALAC
                    "isMedia": True,
                    "latencyMax": 88200,
                    "latencyMin": 11025,
                    "shk": shared_secret,
                    "spf": FRAMES_PER_PACKET,
                    "sr": 44100,
                    "type": 0x60,
                    "supportsDynamicStreamID": False,
                    "streamConnectionID": protocol.rtsp.session_id,
                }]
            })
            stream_info = decode_bplist_from_body(setup_response)["streams"][0]
            protocol.context.control_port = stream_info["controlPort"]
            protocol.context.server_port = stream_info["dataPort"]
            protocol._cipher = Chacha20Cipher8byteNonce(shared_secret, shared_secret)

        default_ap2_send = airplayv2.AirPlayV2.send_audio_packet

        async def send_realtime_alac_packet(stream_client, source, first_packet, transport):
            protocol = stream_client._protocol
            if not isinstance(protocol, airplayv2.AirPlayV2):
                return await original_send_packet(stream_client, source, first_packet, transport)
            context = stream_client.context
            if context.padding_sent >= context.latency:
                return 0

            packet_size = FRAMES_PER_PACKET * context.channels * context.bytes_per_channel
            if (
                _IS_LITTLE_ENDIAN
                and isinstance(source, LivePcmSource)
                and not source._closed
                and source._reader is not None
                and source._frame_size == context.channels * context.bytes_per_channel
                and packet_size % 4 == 0
                and len(source._reader.buffer) >= packet_size
            ):
                payload = source._reader._take_uncompressed_alac(packet_size)
            else:
                frames = await source.readframes(FRAMES_PER_PACKET)
                frame_len = len(frames)
                if not frame_len:
                    frames = _ZERO_PACKET_1408 if packet_size == 1408 else bytes(packet_size)
                    context.padding_sent += FRAMES_PER_PACKET
                elif frame_len != packet_size:
                    frames += bytes(packet_size - frame_len)
                payload = pcm_s16be_to_uncompressed_alac(frames)

            rtpseq = context.rtpseq
            rtptime = context.head_ts + context.latency
            header = _AUDIO_HEADER_PACK(
                0x80,
                0xE0 if first_packet else 0x60,
                rtpseq,
                rtptime,
                stream_client.rtsp.session_id,
            )

            cipher = protocol._cipher
            if type(protocol).send_audio_packet is default_ap2_send and (
                cipher is None or type(cipher) is Chacha20Cipher8byteNonce
            ):
                if cipher is not None:
                    counter = cipher._out_counter
                    nonce = _NONCE_PACK(0, counter)
                    cipher._out_counter = counter + 1
                    encrypted = cipher._enc_out.encrypt(nonce, payload, header[4:12])
                    packet = b"".join((header, encrypted, nonce[4:]))
                else:
                    packet = header + payload
                transport.sendto(packet)
            else:
                rtpseq, packet = await protocol.send_audio_packet(transport, header, payload)

            stream_client._packet_backlog[rtpseq] = packet
            context.rtpseq = (rtpseq + 1) & 0xFFFF
            context.head_ts += FRAMES_PER_PACKET
            return FRAMES_PER_PACKET

        airplayv2.AirPlayV2.setup_audio_stream = setup_realtime_alac
        StreamClient._send_packet = send_realtime_alac_packet
        _airplay2_alac_patch_installed = True


async def stream_with_initial_volume(
    stream,
    source: AudioSource,
    initial_volume: float = 30.0,
    ready_event: asyncio.Event | None = None,
) -> None:
    """Start a stream with the first network volume command after RECORD."""
    from pyatv.const import Protocol
    from pyatv.core.facade import FacadeStream
    from pyatv.protocols.airplay.utils import pct_to_dbfs

    # pyatv 0.18 uses a truthiness check before its post-RECORD setter. Keep a
    # requested mute truthy but acoustically negligible so it cannot fall back
    # to the receiver's manual volume.
    level = max(0.01, min(100.0, float(initial_volume)))
    # The public stream facade does not expose the RAOP playback context.
    raop_stream = stream.get(Protocol.RAOP) if isinstance(stream, FacadeStream) else stream
    raop_stream.playback_manager.context.volume = pct_to_dbfs(level)
    token = _deferred_initial_volume.set(level)
    ready_token = _stream_ready_event.set(ready_event)
    try:
        await stream.stream_file(source)
    finally:
        _stream_ready_event.reset(ready_token)
        _deferred_initial_volume.reset(token)
