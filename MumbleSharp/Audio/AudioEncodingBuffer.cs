using MumbleSharp.Audio.Codecs;
using System;
using System.Collections.Concurrent;

namespace MumbleSharp.Audio
{
    /// <summary>
    /// Collects raw PCM from the microphone and cuts it into fixed-size packets for the encoder.
    /// Every packet holds exactly <see cref="FramesPerPacket"/> 10 ms frames, like the official
    /// Mumble client ("audio per packet") and Mumla ("frames per packet").
    /// </summary>
    public class AudioEncodingBuffer
    {
        /// <summary>Allowed packet lengths in 10 ms frames (10, 20, 40 and 60 ms are valid Opus frame sizes).</summary>
        public static readonly int[] AllowedFramesPerPacket = { 1, 2, 4, 6 };

        private readonly BlockingCollection<TargettedSpeech> _unencodedBuffer = new BlockingCollection<TargettedSpeech>(new ConcurrentQueue<TargettedSpeech>());

        private readonly CodecSet _codecs;
        private readonly int _packetBytes;

        private SpeechTarget _target;
        private uint _targetId;
        private readonly DynamicCircularBuffer _pcmBuffer = new DynamicCircularBuffer();

        // Item pulled from the queue that belongs to a different target; it starts the next transmission.
        private TargettedSpeech? _heldItem;
        // Set when the speaker stopped (or the target changed): finish the current packet and flag it as the last one.
        private bool _pendingFlush;
        // True while a transmission is in progress (a packet has been sent and no terminator yet).
        private bool _transmitting;

        /// <summary>Number of 10 ms frames in every packet.</summary>
        public int FramesPerPacket { get; }

        /// <summary>
        /// Initializes a new instance of the <see cref="AudioEncodingBuffer"/> class.
        /// </summary>
        /// <param name="sampleRate">The sample rate in Hertz (samples per second).</param>
        /// <param name="sampleBits">The sample bit depth.</param>
        /// <param name="sampleChannels">The sample channels (1 for mono, 2 for stereo).</param>
        /// <param name="frameSize">Size of the frame in samples.</param>
        /// <param name="framesPerPacket">10 ms frames per packet: 1, 2 (default), 4 or 6.</param>
        /// <param name="bitrate">Opus bitrate in bits per second (Mumble and Mumla default to 40000).</param>
        public AudioEncodingBuffer(int sampleRate = Constants.DEFAULT_AUDIO_SAMPLE_RATE, byte sampleBits = Constants.DEFAULT_AUDIO_SAMPLE_BITS, byte sampleChannels = Constants.DEFAULT_AUDIO_SAMPLE_CHANNELS, ushort frameSize = Constants.DEFAULT_AUDIO_FRAME_SIZE,
            int framesPerPacket = Constants.DEFAULT_FRAMES_PER_PACKET, int bitrate = Constants.DEFAULT_AUDIO_BITRATE)
        {
            if (Array.IndexOf(AllowedFramesPerPacket, framesPerPacket) < 0)
                throw new ArgumentOutOfRangeException(nameof(framesPerPacket), "Frames per packet must be 1, 2, 4 or 6 (10, 20, 40 or 60 ms).");

            FramesPerPacket = framesPerPacket;
            _packetBytes = sampleRate / 100 * framesPerPacket * (sampleBits / 8) * sampleChannels;
            _codecs = new CodecSet(sampleRate, sampleBits, sampleChannels, frameSize, bitrate);
        }

        /// <summary>
        /// Add some raw PCM data to the buffer to send
        /// </summary>
        public void Add(ArraySegment<byte> pcm, SpeechTarget target, uint targetId)
        {
            _unencodedBuffer.Add(new TargettedSpeech(pcm, target, targetId));
        }

        public void Stop()
        {
            _unencodedBuffer.Add(new TargettedSpeech(stop: true));
        }

        /// <summary>
        /// Encodes the next packet, or returns null if there isn't a whole packet of audio yet.
        /// </summary>
        public EncodedTargettedSpeech? Encode(SpeechCodecs codec)
        {
            var codecInstance = _codecs.GetCodec(codec);

            //Pull PCM until a whole packet is buffered, the speaker stops, or the target changes
            while (!_pendingFlush && _pcmBuffer.Count < _packetBytes)
            {
                TargettedSpeech item;
                if (_heldItem.HasValue)
                {
                    item = _heldItem.Value;
                    _heldItem = null;
                }
                else if (!_unencodedBuffer.TryTake(out item, TimeSpan.FromMilliseconds(1)))
                {
                    break;
                }

                if (item.IsStop)
                {
                    _pendingFlush = true;
                }
                else if (_pcmBuffer.Count == 0 || (_target == item.Target && _targetId == item.TargetId))
                {
                    _pcmBuffer.Write(item.Pcm);
                    _target = item.Target;
                    _targetId = item.TargetId;
                }
                else
                {
                    //New target: finish the current transmission first, then start again with this item
                    _heldItem = item;
                    _pendingFlush = true;
                }
            }

            if (_pcmBuffer.Count >= _packetBytes)
            {
                var pcm = new byte[_packetBytes];
                _pcmBuffer.Read(new ArraySegment<byte>(pcm));

                bool last = _pendingFlush && _pcmBuffer.Count == 0;
                if (last)
                    _pendingFlush = false;

                return MakePacket(codecInstance, pcm, last);
            }

            if (_pendingFlush)
            {
                _pendingFlush = false;

                //Nothing was being sent, so there's nothing to terminate
                if (_pcmBuffer.Count == 0 && !_transmitting)
                    return null;

                //Pad the remainder with silence. An empty buffer still produces one silent packet,
                //because receivers need a packet carrying the terminator flag to end the stream cleanly.
                var pcm = new byte[_packetBytes];
                _pcmBuffer.Read(new ArraySegment<byte>(pcm, 0, _pcmBuffer.Count));
                return MakePacket(codecInstance, pcm, true);
            }

            return null;
        }

        private EncodedTargettedSpeech MakePacket(IVoiceCodec codec, byte[] pcm, bool last)
        {
            _transmitting = !last;
            return new EncodedTargettedSpeech(codec.Encode(new ArraySegment<byte>(pcm)), _target, _targetId, FramesPerPacket, last);
        }

        public struct EncodedTargettedSpeech
        {
            public readonly byte[] EncodedPcm;
            public readonly SpeechTarget Target;
            public readonly uint TargetId;

            /// <summary>Number of 10 ms frames in this packet; the voice sequence number advances by this much.</summary>
            public readonly int Frames;

            /// <summary>True for the last packet of a transmission (sent with the Opus terminator bit).</summary>
            public readonly bool IsLast;

            public EncodedTargettedSpeech(byte[] encodedPcm, SpeechTarget target, uint targetId)
                : this(encodedPcm, target, targetId, Constants.DEFAULT_FRAMES_PER_PACKET, false)
            {
            }

            public EncodedTargettedSpeech(byte[] encodedPcm, SpeechTarget target, uint targetId, int frames, bool isLast)
            {
                TargetId = targetId;
                Target = target;
                EncodedPcm = encodedPcm;
                Frames = frames;
                IsLast = isLast;
            }
        }

        /// <summary>
        /// PCM data targetted at a specific person
        /// </summary>
        private struct TargettedSpeech
        {
            public readonly ArraySegment<byte> Pcm;
            public readonly SpeechTarget Target;
            public readonly uint TargetId;

            public readonly bool IsStop;

            public TargettedSpeech(ArraySegment<byte> pcm, SpeechTarget target, uint targetId)
            {
                TargetId = targetId;
                Target = target;
                Pcm = pcm;

                IsStop = false;
            }

            public TargettedSpeech(bool stop = true)
            {
                IsStop = stop;

                Pcm = default(ArraySegment<byte>);
                Target = SpeechTarget.Normal;
                TargetId = 0;
            }
        }
    }
}
