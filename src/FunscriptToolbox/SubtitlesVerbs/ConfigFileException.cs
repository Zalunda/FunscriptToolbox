using Newtonsoft.Json;
using System;

namespace FunscriptToolbox.SubtitlesVerbs
{
    /// <summary>
    /// A configuration file that can't be read / merged (see SubtitleGeneratorConfigLoader): which file, and where in it when the JSON
    /// error says it. 'Fix configuration' of the web UI opens that file at that line.
    /// </summary>
    public sealed class ConfigFileException : Exception
    {
        public ConfigFileException(string message, string filePath, Exception innerException)
            : base(message, innerException)
        {
            this.FilePath = filePath;
            switch (innerException)
            {
                case JsonReaderException reader when reader.LineNumber > 0:
                    this.Line = reader.LineNumber;
                    this.Position = reader.LinePosition;
                    break;
                case JsonSerializationException serialization when serialization.LineNumber > 0:
                    this.Line = serialization.LineNumber;
                    this.Position = serialization.LinePosition;
                    break;
            }
        }

        public string FilePath { get; }

        /// <summary>The line of the error in the file (1 = the first one), null: not known.</summary>
        public int? Line { get; }

        public int? Position { get; }
    }
}
