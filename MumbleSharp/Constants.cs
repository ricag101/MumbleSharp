
namespace MumbleSharp
{
    public static class Constants
    {
        public const int DEFAULT_AUDIO_SAMPLE_RATE = 48000;
        public const byte DEFAULT_AUDIO_SAMPLE_BITS = 16;
        public const byte DEFAULT_AUDIO_SAMPLE_CHANNELS = 1;
        public const ushort DEFAULT_AUDIO_FRAME_SIZE = 960;

        /// <summary>Voice packets carry this many 10 ms frames (2 = 20 ms, the Mumble and Mumla default).</summary>
        public const int DEFAULT_FRAMES_PER_PACKET = 2;

        /// <summary>Opus bitrate in bits per second (Mumble's and Mumla's default "quality").</summary>
        public const int DEFAULT_AUDIO_BITRATE = 40000;
    }
}
