using FunscriptToolbox.Properties;
using System;
using System.IO;

namespace FunscriptToolbox
{
    /// <summary>
    /// Where the tools downloaded by FunscriptToolbox go (ffmpeg, Whisper): the setting 'ToolsFolder' (FunscriptToolbox.dll.config).
    /// Relative: from the folder of FunscriptToolbox ('Tools', the default: next to it); or a full path; %variables% expanded.
    /// </summary>
    internal static class ToolsLocation
    {
        public static string Folder
        {
            get
            {
                var setting = Settings.Default.ToolsFolder?.Trim();
                if (string.IsNullOrEmpty(setting))
                    throw new Exception("The setting 'ToolsFolder' of FunscriptToolbox.dll.config is empty: it should be the folder of the tools downloaded by FunscriptToolbox (ex. 'Tools': next to FunscriptToolbox, or a full path).");
                return Path.GetFullPath(Environment.ExpandEnvironmentVariables(setting), AppContext.BaseDirectory);
            }
        }
    }
}
