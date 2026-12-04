using FunscriptToolbox.Core;
using FunscriptToolbox.Properties;
using System;
using System.IO;

namespace FunscriptToolbox
{
    /// <summary>
    /// The formats of the audio signatures saved in the files (see AudioSignatureFormat), from the settings (FunscriptToolbox.dll.config):
    /// AudioSignatureVersion (.asig, .funscript) and AudioSignatureVersionSrt (hidden in a .srt). The signatures in memory: lossless.
    /// </summary>
    internal static class AudioSignatureVersions
    {
        /// <summary>The signature to save in a .asig / .funscript (its format: the setting AudioSignatureVersion).</summary>
        public static AudioSignature ForFunscript(AudioSignature signature)
            => signature.WithFormat(Get(nameof(Settings.AudioSignatureVersion), Settings.Default.AudioSignatureVersion));

        /// <summary>The signature to hide in a .srt (its format: the setting AudioSignatureVersionSrt).</summary>
        public static AudioSignature ForSrt(AudioSignature signature)
            => signature.WithFormat(Get(nameof(Settings.AudioSignatureVersionSrt), Settings.Default.AudioSignatureVersionSrt));

        private static AudioSignatureFormat Get(string name, string value)
        {
            value = value?.Trim();
            if (string.IsNullOrEmpty(value))
                throw new Exception($"The setting '{name}' (FunscriptToolbox.dll.config) is empty: set the version of the audio signatures to save (ex. '2/L4/120').");
            try
            {
                return AudioSignatureFormat.Parse(value);
            }
            catch (InvalidDataException ex)
            {
                throw new Exception($"The setting '{name}' (FunscriptToolbox.dll.config) is not a version of audio signature: {ex.Message}");
            }
        }
    }
}
