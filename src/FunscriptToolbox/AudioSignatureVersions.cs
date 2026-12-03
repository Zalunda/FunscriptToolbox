using FunscriptToolbox.Core;
using FunscriptToolbox.Properties;
using System;
using System.IO;

namespace FunscriptToolbox
{
    /// <summary>
    /// The versions of the audio signatures saved in the files (see AudioSignatureCodec), from the settings (FunscriptToolbox.dll.config):
    /// AudioSignatureVersion (.asig, .funscript) and AudioSignatureVersionSrt (hidden in a .srt). The signatures in memory: lossless.
    /// </summary>
    internal static class AudioSignatureVersions
    {
        /// <summary>The signature to save in a .asig / .funscript (its version: the setting AudioSignatureVersion).</summary>
        public static AudioSignature ForFunscript(AudioSignature signature)
            => signature.WithVersion(Get(nameof(Settings.AudioSignatureVersion), Settings.Default.AudioSignatureVersion, signature.NbSamplesPerSecond));

        /// <summary>The signature to hide in a .srt (its version: the setting AudioSignatureVersionSrt).</summary>
        public static AudioSignature ForSrt(AudioSignature signature)
            => signature.WithVersion(Get(nameof(Settings.AudioSignatureVersionSrt), Settings.Default.AudioSignatureVersionSrt, signature.NbSamplesPerSecond));

        private static string Get(string name, string value, int nbSamplesPerSecond)
        {
            value = value?.Trim();
            if (string.IsNullOrEmpty(value))
                throw new Exception($"The setting '{name}' (FunscriptToolbox.dll.config) is empty: set the version of the audio signatures to save (ex. '2/L4/120').");
            try
            {
                AudioSignatureCodec.Validate(value, nbSamplesPerSecond);
            }
            catch (InvalidDataException ex)
            {
                throw new Exception($"The setting '{name}' (FunscriptToolbox.dll.config) is not a version of audio signature: {ex.Message}");
            }
            return value;
        }
    }
}
