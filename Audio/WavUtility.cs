using System;
using System.IO;
using UnityEngine;

namespace Phoney.Audio;

public static class WavUtility
{
    private const int HeaderSize = 44;

    /// <summary>
    /// Resamples arbitrary PCM float audio to 16,000 Hz Mono (the exact format required by Whisper).
    /// </summary>
    public static float[] ResampleTo16kMono(float[] samples, int srcRate, int srcChannels)
    {
        if (samples == null || samples.Length == 0) return Array.Empty<float>();

        // 1. Convert to Mono by averaging channels
        int frameCount = samples.Length / Math.Max(1, srcChannels);
        float[] monoSamples = new float[frameCount];

        if (srcChannels > 1)
        {
            for (int i = 0; i < frameCount; i++)
            {
                float sum = 0f;
                for (int c = 0; c < srcChannels; c++)
                {
                    sum += samples[i * srcChannels + c];
                }
                monoSamples[i] = sum / srcChannels;
            }
        }
        else
        {
            Array.Copy(samples, monoSamples, frameCount);
        }

        if (srcRate == 16000)
        {
            return monoSamples;
        }

        // 2. Linear interpolation to 16,000 Hz
        int targetLength = (int)((long)frameCount * 16000 / srcRate);
        if (targetLength <= 0) return Array.Empty<float>();

        float[] resampled = new float[targetLength];
        double ratio = (double)(frameCount - 1) / Math.Max(1, targetLength - 1);

        for (int i = 0; i < targetLength; i++)
        {
            double srcIdx = i * ratio;
            int lowIdx = (int)srcIdx;
            int highIdx = Math.Min(lowIdx + 1, frameCount - 1);
            float frac = (float)(srcIdx - lowIdx);

            resampled[i] = Mathf.Lerp(monoSamples[lowIdx], monoSamples[highIdx], frac);
        }

        return resampled;
    }

    /// <summary>
    /// Converts raw PCM float samples (-1.0f to 1.0f) into a 16-bit PCM RIFF WAV byte array.
    /// </summary>
    public static byte[] ToWavBytes(float[] samples, int sampleRate, int channels)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);

        int sampleCount = samples.Length;
        int byteRate = sampleRate * channels * 2;
        short blockAlign = (short)(channels * 2);

        // RIFF header
        writer.Write("RIFF".ToCharArray());
        writer.Write(HeaderSize + (sampleCount * 2) - 8);
        writer.Write("WAVE".ToCharArray());

        // fmt chunk
        writer.Write("fmt ".ToCharArray());
        writer.Write(16); // Subchunk1Size for PCM
        writer.Write((short)1); // AudioFormat: 1 = PCM
        writer.Write((short)channels);
        writer.Write(sampleRate);
        writer.Write(byteRate);
        writer.Write(blockAlign);
        writer.Write((short)16); // BitsPerSample

        // data chunk
        writer.Write("data".ToCharArray());
        writer.Write(sampleCount * 2);

        // PCM 16-bit samples
        for (int i = 0; i < sampleCount; i++)
        {
            float s = Mathf.Clamp(samples[i], -1.0f, 1.0f);
            short sample16 = (short)(s * 32767f);
            writer.Write(sample16);
        }

        return stream.ToArray();
    }

    /// <summary>
    /// Creates an in-memory Unity AudioClip from float PCM samples.
    /// </summary>
    public static AudioClip CreateAudioClip(float[] samples, int sampleRate, int channels, string clipName = "PhoneyVoiceClip")
    {
        int lengthSamples = samples.Length / Math.Max(1, channels);
        AudioClip clip = AudioClip.Create(clipName, lengthSamples, channels, sampleRate, false);
        clip.SetData(samples, 0);
        return clip;
    }

    // ─── G.711 μ-law Network Voice Codec (16 kHz mono, 16 KB/sec) ────────────

    private const int MuLawBias = 0x84;
    private const int MuLawMax = 0x7FFF - MuLawBias; // 32635

    /// <summary>
    /// Downsamples arbitrary float PCM audio to 16 kHz mono and encodes it as 8-bit G.711 μ-law.
    /// </summary>
    public static byte[] EncodeMuLaw16k(float[] samples, int srcRate, int srcChannels)
    {
        float[] mono16k = ResampleTo16kMono(samples, srcRate, srcChannels);
        byte[] encoded = new byte[mono16k.Length];
        for (int i = 0; i < mono16k.Length; i++)
        {
            float clamped = Mathf.Clamp(mono16k[i], -1f, 1f);
            int pcm = (int)(clamped * 32767f);
            encoded[i] = LinearToMuLawSample(pcm);
        }
        return encoded;
    }

    /// <summary>
    /// Decodes 8-bit G.711 μ-law bytes back into normalized float PCM samples (-1.0f to 1.0f).
    /// </summary>
    public static float[] DecodeMuLaw(byte[] encoded)
    {
        if (encoded == null || encoded.Length == 0) return Array.Empty<float>();
        float[] samples = new float[encoded.Length];
        for (int i = 0; i < encoded.Length; i++)
        {
            samples[i] = MuLawToLinearSample(encoded[i]) / 32768f;
        }
        return samples;
    }

    private static byte LinearToMuLawSample(int sample)
    {
        int sign = (sample >> 8) & 0x80;
        if (sign != 0) sample = -sample;
        if (sample > MuLawMax) sample = MuLawMax;
        sample += MuLawBias;

        int exponent = 7;
        for (int expMask = 0x4000; (sample & expMask) == 0 && exponent > 0; exponent--, expMask >>= 1) { }
        int mantissa = (sample >> (exponent + 3)) & 0x0F;
        return (byte)~(sign | (exponent << 4) | mantissa);
    }

    private static short MuLawToLinearSample(byte mulaw)
    {
        int val = ~mulaw;
        int sign = val & 0x80;
        int exponent = (val >> 4) & 0x07;
        int mantissa = val & 0x0F;
        int sample = ((mantissa << 3) + MuLawBias) << exponent;
        sample -= MuLawBias;
        return (short)(sign != 0 ? -sample : sample);
    }
}
