using System.Text.Json;
using AirBridge.App;
using AirBridge.Core;

namespace AirBridge.Tests;

/// <summary>
/// Exercises the real cross-process audio path without any physical speaker or
/// network scan: C# AirBridgeController -> PcmBroadcastHub -> SharedAudioPump ->
/// Windows PipeAudioServer -> real Python host.py -> LivePcmSource (IOCP pipe) ->
/// AirPlay 2 uncompressed ALAC + ChaCha20-Poly1305 -> 127.0.0.1 loopback UDP.
/// </summary>
public sealed class LoopbackRaopPipelineTests
{
    private const string LoopbackHostScript = """
        import array
        import asyncio
        import json
        import os
        import struct
        import sys
        from pathlib import Path
        from types import SimpleNamespace

        raop_dir = __RAOP_DIR__
        evidence_path = Path(__EVIDENCE_PATH__)
        if raop_dir not in sys.path:
            sys.path.insert(0, raop_dir)

        from cryptography.hazmat.primitives.ciphers.aead import ChaCha20Poly1305
        import pyatv.protocols.raop as raop
        from pyatv.const import DeviceModel, OperatingSystem, PairingRequirement, Protocol
        from pyatv.protocols.raop.protocols import StreamContext
        from pyatv.protocols.raop.protocols.airplayv2 import AirPlayV2
        from pyatv.protocols.raop.stream_client import StreamClient
        from pyatv.settings import Settings
        from pyatv.support.chacha20 import Chacha20Cipher8byteNonce

        import host as host_module
        import live_stream

        TEST_KEY = bytes(range(32))
        SESSION_ID = 0x5150A1B2

        evidence = {
            "open_source_returned_live_source": False,
            "post_record_volume_rtsp_calls": 0,
            "live_volumes": [],
            "packets_received": 0,
            "decrypt_errors": 0,
            "alac_errors": 0,
            "sequence_gaps": 0,
            "signal_packets": 0,
            "stereo_parity_errors": 0,
            "peak_amplitude": 0,
            "signal_frames": 0,
            "zero_crossings": 0,
            "measured_frequency_hz": 0.0,
        }


        class LoopbackUdpReceiver(asyncio.DatagramProtocol):
            def __init__(self) -> None:
                self._aead = ChaCha20Poly1305(TEST_KEY)
                self._expected_seq = None
                self._prev_sign = 0

            def datagram_received(self, data: bytes, addr) -> None:
                evidence["packets_received"] += 1
                if len(data) < 20:
                    evidence["decrypt_errors"] += 1
                    return
                header = data[:12]
                v_flags, ptype, seq, _rtptime, ssrc = struct.unpack(">BBHII", header)
                if v_flags != 0x80 or (ptype & 0x7F) != 0x60 or ssrc != SESSION_ID:
                    evidence["decrypt_errors"] += 1
                    return
                if self._expected_seq is not None and seq != self._expected_seq:
                    evidence["sequence_gaps"] += 1
                self._expected_seq = (seq + 1) & 0xFFFF

                nonce = b"\x00\x00\x00\x00" + data[-8:]
                ciphertext = data[12:-8]
                try:
                    payload = self._aead.decrypt(nonce, ciphertext, header[4:12])
                except Exception:
                    evidence["decrypt_errors"] += 1
                    return

                if len(payload) != 1412:
                    evidence["alac_errors"] += 1
                    return
                bits = int.from_bytes(payload, "big")
                if (bits & 0x1FF) != (0b111 << 6):
                    evidence["alac_errors"] += 1
                    return
                raw = (bits >> 9).to_bytes(len(payload) - 1, "big")
                if raw[:3] != b"\x10\x00\x01":
                    evidence["alac_errors"] += 1
                    return

                # Unwrap big-endian stereo PCM back to canonical s16le samples.
                pcm_le = live_stream.s16le_to_airplay(raw[3:])
                samples = array.array("h")
                samples.frombytes(pcm_le)
                if sys.byteorder != "little":
                    samples.byteswap()

                packet_peak = 0
                for idx in range(0, len(samples), 2):
                    left = samples[idx]
                    right = samples[idx + 1]
                    if left != right:
                        evidence["stereo_parity_errors"] += 1
                    amp = abs(left)
                    if amp > packet_peak:
                        packet_peak = amp

                if packet_peak > 100:
                    evidence["signal_packets"] += 1
                    if packet_peak > evidence["peak_amplitude"]:
                        evidence["peak_amplitude"] = packet_peak
                    for idx in range(0, len(samples), 2):
                        sample = samples[idx]
                        sign = 1 if sample > 0 else (-1 if sample < 0 else 0)
                        if sign != 0:
                            if self._prev_sign != 0 and sign != self._prev_sign:
                                evidence["zero_crossings"] += 1
                            self._prev_sign = sign
                        evidence["signal_frames"] += 1


        class LoopbackRtsp:
            def __init__(self) -> None:
                self.session_id = SESSION_ID

            async def set_parameter(self, parameter: str, value: str) -> None:
                if parameter == "volume":
                    evidence["post_record_volume_rtsp_calls"] += 1


        class LoopbackAudio:
            async def set_volume(self, volume: float) -> None:
                evidence["live_volumes"].append(float(volume))


        class LoopbackStream:
            def __init__(self, receiver_port: int) -> None:
                self._receiver_port = receiver_port
                self._context = StreamContext()
                self._context.sample_rate = 44100
                self._context.channels = 2
                self._context.bytes_per_channel = 2
                self._context.latency = 88200
                self._context.rtpseq = 100
                self._context.head_ts = 1000
                self.playback_manager = SimpleNamespace(context=self._context)

            async def stream_file(self, source) -> None:
                opened = await raop.open_source(source, 44100, 2, 2)
                evidence["open_source_returned_live_source"] = opened is source
                rtsp = LoopbackRtsp()
                ap2 = AirPlayV2(self._context, rtsp)
                ap2._cipher = Chacha20Cipher8byteNonce(TEST_KEY, TEST_KEY)
                client = StreamClient(rtsp, self._context, ap2, Settings())
                # Exercises the patched StreamClient.set_volume -> stream_ready seam.
                await client.set_volume(self._context.volume)

                loop = asyncio.get_running_loop()
                sender_transport, _ = await loop.create_datagram_endpoint(
                    asyncio.DatagramProtocol,
                    remote_addr=("127.0.0.1", self._receiver_port),
                )
                try:
                    first_packet = True
                    while True:
                        frames = await StreamClient._send_packet(client, opened, first_packet, sender_transport)
                        first_packet = False
                        if frames <= 0:
                            break
                        await asyncio.sleep(0)
                finally:
                    sender_transport.close()


        class LoopbackAtv:
            def __init__(self, receiver_port: int) -> None:
                self.stream = LoopbackStream(receiver_port)
                self.audio = LoopbackAudio()
                self.closed = False

            def close(self) -> None:
                self.closed = True


        async def run() -> None:
            loop = asyncio.get_running_loop()
            receiver_transport, _ = await loop.create_datagram_endpoint(
                LoopbackUdpReceiver,
                local_addr=("127.0.0.1", 0),
            )
            receiver_port = receiver_transport.get_extra_info("sockname")[1]

            raop_service = SimpleNamespace(
                identifier="loopback-raop-1",
                pairing=PairingRequirement.NotNeeded,
                credentials=None,
                requires_password=False,
            )
            fake_config = SimpleNamespace(
                identifier="loopback-raop-1",
                name="Loopback Speaker",
                address="127.0.0.1",
                device_info=SimpleNamespace(
                    model=DeviceModel.HomePodMini,
                    operating_system=OperatingSystem.TvOS,
                    model_str="HomePod mini",
                    raw_model="AudioAccessory5,1",
                ),
                get_service=lambda protocol: raop_service if protocol == Protocol.RAOP else None,
            )

            async def fake_scan(_loop, timeout=5, storage=None):
                return [fake_config]

            async def fake_connect(_config, _loop, storage=None, protocol=None):
                return LoopbackAtv(receiver_port)

            host_module.pyatv.scan = fake_scan
            host_module.pyatv.connect = fake_connect
            try:
                await host_module.main()
            finally:
                await asyncio.sleep(0.05)
                receiver_transport.close()
                if evidence["signal_frames"] > 0:
                    duration_seconds = evidence["signal_frames"] / 44100.0
                    evidence["measured_frequency_hz"] = (evidence["zero_crossings"] / 2.0) / duration_seconds
                evidence_path.write_text(json.dumps(evidence, indent=2), encoding="utf-8")


        if __name__ == "__main__":
            asyncio.run(run())
        """;

    [Fact]
    public async Task RealControllerPipeAndPythonHostStreamDecryptableAlacOverLoopbackUdp()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "AirBridge-loopback-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var hostScriptPath = Path.Combine(tempDir, "loopback_host.py");
        var evidencePath = Path.Combine(tempDir, "evidence.json");
        var raopDir = Path.Combine(AppContext.BaseDirectory, "RaopHost");
        Assert.True(File.Exists(Path.Combine(raopDir, "host.py")), $"Expected bundled host.py in {raopDir}.");
        Assert.True(File.Exists(Path.Combine(raopDir, "live_stream.py")), $"Expected bundled live_stream.py in {raopDir}.");

        var pythonPath = PythonRaopClient.FindRuntime(AppContext.BaseDirectory).Runtime;
        Assert.True(File.Exists(pythonPath), "Checkout .venv Python 3.12 interpreter is required. Run scripts/bootstrap.ps1.");

        var script = LoopbackHostScript
            .Replace("__RAOP_DIR__", JsonSerializer.Serialize(raopDir), StringComparison.Ordinal)
            .Replace("__EVIDENCE_PATH__", JsonSerializer.Serialize(evidencePath), StringComparison.Ordinal);
        await File.WriteAllTextAsync(hostScriptPath, script);

        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var capture = new FixtureAudioCaptureService();
            await using var raop = new PythonRaopClient(pythonPath, hostScriptPath);
            await using var controller = new AirBridgeController(raop, capture);
            capture.WritePcm = controller.AppendCapturedPcm;
            controller.ConfigureSettings(new AirBridgeSettings { SilenceStandbyEnabled = false });

            await controller.InitializeAsync(deadline.Token);
            var receivers = await controller.DiscoverAsync(deadline.Token);
            var receiver = Assert.Single(receivers);
            Assert.Equal("loopback-raop-1", receiver.Id);
            Assert.Equal("Loopback Speaker", receiver.Name);
            Assert.Equal("homepod", receiver.DeviceType);

            await controller.StartSystemAsync([receiver], new Dictionary<string, int> { [receiver.Id] = 30 }, deadline.Token);

            var streamDeadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while (controller.Coordinator.Route.State != StreamState.Streaming)
            {
                Assert.True(DateTimeOffset.UtcNow < streamDeadline, $"Route did not reach Streaming (current: {controller.Coordinator.Route.State}).");
                await Task.Delay(25, deadline.Token);
            }

            // Pump live 523.25 Hz PCM across the real named pipe into Python host.py -> LivePcmSource -> ALAC/ChaCha20 -> UDP.
            await Task.Delay(450, deadline.Token);
            await controller.SetReceiverVolumeAsync(receiver.Id, 48, deadline.Token);
            Assert.Equal(48, Assert.Single(controller.ReceiverPlayback).Volume);
            await Task.Delay(150, deadline.Token);

            await controller.ShutdownAsync(deadline.Token);

            Assert.True(File.Exists(evidencePath), "Loopback Python host did not write evidence.json on shutdown.");
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(evidencePath, deadline.Token));
            var root = doc.RootElement;

            Assert.True(root.GetProperty("open_source_returned_live_source").GetBoolean());
            Assert.Equal(1, root.GetProperty("post_record_volume_rtsp_calls").GetInt32());
            var liveVolumes = root.GetProperty("live_volumes").EnumerateArray().Select(item => item.GetDouble()).ToArray();
            Assert.Equal([48.0], liveVolumes);
            Assert.True(root.GetProperty("packets_received").GetInt32() >= 15, $"Expected >=15 UDP packets, got {root}.");
            Assert.Equal(0, root.GetProperty("decrypt_errors").GetInt32());
            Assert.Equal(0, root.GetProperty("alac_errors").GetInt32());
            Assert.Equal(0, root.GetProperty("sequence_gaps").GetInt32());
            Assert.True(root.GetProperty("signal_packets").GetInt32() >= 10, $"Expected >=10 signal packets, got {root}.");
            Assert.Equal(0, root.GetProperty("stereo_parity_errors").GetInt32());

            var peak = root.GetProperty("peak_amplitude").GetInt32();
            Assert.InRange(peak, 2000, 2600);
            var freq = root.GetProperty("measured_frequency_hz").GetDouble();
            Assert.InRange(freq, 490.0, 555.0);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
