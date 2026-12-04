using System;
using System.IO;
using System.Linq;
using System.Text;

namespace FunscriptToolbox.SubtitlesVerbs.Infra
{
    /// <summary>
    /// 'Fix configuration' of the web UI (a scene whose configuration can't be read, see NeedsUserException.ConfigFixActionPrefix): the
    /// configuration files of the scene (see SubtitleGeneratorConfigLoader.GetSceneConfigFiles, never the '.private.config'), one of them
    /// read, and written back once it can be read. The page gives the scene and the number of the file in the list, never a path.
    /// </summary>
    internal sealed class ConfigFileFixer
    {
        private readonly string r_baseConfigPath;

        public ConfigFileFixer(string baseConfigPath)
        {
            r_baseConfigPath = Path.GetFullPath(baseConfigPath);
        }

        private string RootFolder => Path.GetDirectoryName(r_baseConfigPath);

        private (string Path, string Folder, string Kind, bool Exists)[] FilesOf(string sceneFolder)
            => SubtitleGeneratorConfigLoader.GetSceneConfigFiles(r_baseConfigPath, Path.Combine(sceneFolder, "_scene_.mp4")).ToArray();

        /// <summary>The files of the scene: { index, file (relative to the main folder), folder, kind, exists, scene (in the folder of the scene) }.</summary>
        public object List(string sceneFolder)
        {
            var sceneRelative = Path.GetRelativePath(RootFolder, Path.GetFullPath(sceneFolder));
            if (sceneRelative == ".") sceneRelative = string.Empty;
            return new
            {
                files = FilesOf(sceneFolder).Select((f, i) => new
                {
                    index = i,
                    file = Path.GetRelativePath(RootFolder, f.Path),
                    folder = f.Folder,
                    kind = f.Kind,
                    exists = f.Exists,
                    scene = string.Equals(f.Folder, sceneRelative, StringComparison.OrdinalIgnoreCase)
                }).ToArray()
            };
        }

        /// <summary>The text of a file of the scene ("" when it doesn't exist yet), or null: no such file.</summary>
        public object Read(string sceneFolder, int index)
        {
            var files = FilesOf(sceneFolder);
            if (index < 0 || index >= files.Length)
                return null;
            var file = files[index];
            return new { file = Path.GetRelativePath(RootFolder, file.Path), exists = file.Exists, text = file.Exists ? File.ReadAllText(file.Path) : string.Empty };
        }

        /// <summary>
        /// Writes a file of the scene, only when the text can be read as a configuration file: { ok, message, line }. The file before is
        /// kept in '.bak'; its encoding (with or without BOM) and its line endings are kept.
        /// </summary>
        public object Write(string sceneFolder, int index, string text)
        {
            var files = FilesOf(sceneFolder);
            if (index < 0 || index >= files.Length)
                return new { ok = false, message = "Unknown file.", line = (int?)null };
            var path = files[index].Path;
            // (a BOM in the text itself, invisible in the page: not a character of the configuration, the encoding of the file keeps its own)
            text = (text ?? string.Empty).TrimStart('﻿');
            var error = SubtitleGeneratorConfigLoader.CheckConfigText(path, text);
            if (error != null)
                return new { ok = false, message = $"Not saved, it still can't be read: {error.InnerException?.Message ?? error.Message}", line = error.Line };
            // (as the file was: its BOM, its line endings (the page gives '\n'))
            var hasBom = true;
            var newLine = Environment.NewLine;
            if (File.Exists(path))
            {
                var bytes = File.ReadAllBytes(path);
                hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
                var old = Encoding.UTF8.GetString(bytes);
                newLine = old.Contains("\r\n") ? "\r\n" : old.Contains('\n') ? "\n" : Environment.NewLine;
                File.Copy(path, path + ".bak", overwrite: true);
            }
            File.WriteAllText(path, text.Replace("\r\n", "\n").Replace("\n", newLine), new UTF8Encoding(hasBom));
            SubtitleGeneratorConfigLoader.NotifyConfigFileWritten(path);
            return new { ok = true, message = $"Saved: '{Path.GetRelativePath(RootFolder, path)}'.", line = (int?)null };
        }
    }
}
