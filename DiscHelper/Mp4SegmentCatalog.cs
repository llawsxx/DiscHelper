using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace DiscHelper
{
    public sealed class Mp4SegmentManifest
    {
        public string SourcePath;
        public string DestinationName;
        public long OriginalLength;
        public List<Mp4PlaybackSegment> Segments = new List<Mp4PlaybackSegment>();

        public Mp4SegmentManifest Clone()
        {
            return new Mp4SegmentManifest
            {
                SourcePath = SourcePath,
                DestinationName = DestinationName,
                OriginalLength = OriginalLength,
                Segments = (Segments ?? new List<Mp4PlaybackSegment>()).Select(segment => segment == null ? null :
                    new Mp4PlaybackSegment { FileName = segment.FileName, Offset = segment.Offset,
                        Length = segment.Length, Index = segment.Index, Total = segment.Total }).ToList()
            };
        }

        internal bool ContentEquals(Mp4SegmentManifest other)
        {
            return other != null && SourcePath == other.SourcePath && DestinationName == other.DestinationName &&
                OriginalLength == other.OriginalLength && Segments != null && other.Segments != null &&
                Segments.Count == other.Segments.Count && Segments.Zip(other.Segments, (a, b) =>
                    a == null || b == null ? ReferenceEquals(a, b) : a.FileName == b.FileName &&
                    a.Offset == b.Offset && a.Length == b.Length && a.Index == b.Index && a.Total == b.Total).All(equal => equal);
        }
    }

    internal static class Mp4SegmentCatalog
    {
        private static readonly Regex Suffix = new Regex(@"\.Segment_(\d+)(?:_of_(\d+))?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static IEnumerable<IGrouping<string, PersistedFileItem>> Groups(IEnumerable<PersistedDiscItem> discs)
        {
            return (discs ?? Enumerable.Empty<PersistedDiscItem>()).Where(disc => disc != null && disc.IsAvailable)
                .SelectMany(disc => disc.FileItems ?? new List<PersistedFileItem>())
                .Where(IsVideoSegment).GroupBy(FileKey, StringComparer.OrdinalIgnoreCase).Where(group => group.Key != null);
        }

        private static bool IsVideoSegment(PersistedFileItem file)
        {
            return file != null && file.StartPos >= 0 && string.IsNullOrEmpty(file.CommandExe) &&
                !string.IsNullOrEmpty(file.Name) && !string.IsNullOrEmpty(file.DestName) &&
                Suffix.IsMatch(file.DestName) && Mp4PlaybackPackage.IsSupportedExtension(Suffix.Replace(file.DestName, ""));
        }

        internal static string Key(string sourcePath, string destinationName)
        {
            if (string.IsNullOrEmpty(sourcePath) || string.IsNullOrEmpty(destinationName)) return null;
            try { return Path.GetFullPath(sourcePath) + "\0" + destinationName.Replace('/', '\\'); }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (PathTooLongException) { return null; }
        }

        private static string SimpleFileName(string path)
        {
            try { return Path.GetFileName(path); }
            catch (ArgumentException) { return null; }
        }

        private static string FileKey(PersistedFileItem file)
        {
            return Key(file.Name, Suffix.Replace(file.DestName, ""));
        }

        private static bool IsComplete(Mp4SegmentManifest manifest)
        {
            if (manifest == null || manifest.OriginalLength <= 0 || manifest.Segments == null || manifest.Segments.Count < 2 ||
                string.IsNullOrEmpty(manifest.SourcePath) || string.IsNullOrEmpty(manifest.DestinationName)) return false;
            long offset = 0;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int index = 0; index < manifest.Segments.Count; index++)
            {
                Mp4PlaybackSegment segment = manifest.Segments[index];
                if (segment == null || string.IsNullOrEmpty(segment.FileName) ||
                    SimpleFileName(segment.FileName) != segment.FileName || !names.Add(segment.FileName) ||
                    segment.Offset != offset || segment.Length <= 0 || segment.Length > manifest.OriginalLength - offset ||
                    segment.Index != index + 1 || segment.Total != manifest.Segments.Count) return false;
                Match match = Suffix.Match(segment.FileName);
                int number, total;
                if (!match.Success || !int.TryParse(match.Groups[1].Value, out number) || number != index + 1 ||
                    (match.Groups[2].Success && (!int.TryParse(match.Groups[2].Value, out total) || total != segment.Total)) ||
                    !string.Equals(Suffix.Replace(segment.FileName, ""), SimpleFileName(manifest.DestinationName),
                        StringComparison.OrdinalIgnoreCase)) return false;
                offset += segment.Length;
            }
            return offset == manifest.OriginalLength;
        }

        private static Mp4SegmentManifest FromCompleteFiles(IEnumerable<PersistedFileItem> files)
        {
            var ordered = files.OrderBy(file => file.StartPos).ToList();
            if (ordered.Count < 2) return null;
            var manifest = new Mp4SegmentManifest
            {
                SourcePath = Path.GetFullPath(ordered[0].Name),
                DestinationName = Suffix.Replace(ordered[0].DestName, "")
            };
            long length = 0;
            bool allTotalsDeclared = true;
            foreach (PersistedFileItem file in ordered)
            {
                if (file.StartPos != length || file.Size <= 0 || file.Size > long.MaxValue - length) return null;
                Match match = Suffix.Match(file.DestName);
                int index, total;
                if (!match.Success || !int.TryParse(match.Groups[1].Value, out index)) return null;
                total = ordered.Count;
                if (match.Groups[2].Success)
                {
                    if (!int.TryParse(match.Groups[2].Value, out total)) return null;
                }
                else allTotalsDeclared = false;
                manifest.Segments.Add(new Mp4PlaybackSegment
                {
                    FileName = SimpleFileName(file.DestName), Offset = file.StartPos, Length = file.Size,
                    Index = index, Total = total
                });
                length += file.Size;
            }
            manifest.OriginalLength = length;
            if (!IsComplete(manifest)) return null;
            // Legacy names without a total need the original file to prove that the list is complete.
            try
            {
                var source = new FileInfo(manifest.SourcePath);
                if (source.Exists ? source.Length != length : !allTotalsDeclared) return null;
            }
            catch (IOException) { if (!allTotalsDeclared) return null; }
            catch (UnauthorizedAccessException) { if (!allTotalsDeclared) return null; }
            return manifest;
        }

        private static bool Matches(Mp4SegmentManifest manifest, string key, IEnumerable<PersistedFileItem> files)
        {
            if (!IsComplete(manifest) || !string.Equals(Key(manifest.SourcePath, manifest.DestinationName), key,
                StringComparison.OrdinalIgnoreCase)) return false;
            return files.All(file => manifest.Segments.Any(segment =>
                string.Equals(segment.FileName, SimpleFileName(file.DestName), StringComparison.OrdinalIgnoreCase) &&
                segment.Offset == file.StartPos && segment.Length == file.Size));
        }

        internal static Mp4SegmentManifest Resolve(IEnumerable<PersistedFileItem> currentFiles,
            IEnumerable<Mp4SegmentManifest> manifests)
        {
            var files = currentFiles.ToList();
            var complete = FromCompleteFiles(files);
            if (complete != null) return complete;
            string key = files.Count == 0 ? null : FileKey(files[0]);
            var saved = (manifests ?? Enumerable.Empty<Mp4SegmentManifest>()).FirstOrDefault(item => Matches(item, key, files));
            if (saved != null) return saved.Clone();
            string name = files.Count == 0 ? "" : Suffix.Replace(files[0].DestName, "");
            throw new InvalidDataException("缺少与当前分段匹配的完整 MP4/MOV 分段清单，无法生成独立头【" + name +
                "】。请恢复该视频的完整分段分配记录后重试。");
        }

        internal static bool Refresh(Settings settings, IEnumerable<PersistedDiscItem> discs, bool recoverHistory)
        {
            if (settings.Mp4SegmentManifests == null) settings.Mp4SegmentManifests = new List<Mp4SegmentManifest>();
            var groups = Groups(discs).ToList();
            bool changed = false;
            foreach (var group in groups)
            {
                var complete = FromCompleteFiles(group);
                if (complete != null) changed |= Store(settings.Mp4SegmentManifests, complete);
            }
            var unresolved = groups.Where(group => !settings.Mp4SegmentManifests.Any(item => Matches(item, group.Key, group))).ToList();
            if (!recoverHistory || unresolved.Count == 0) return changed;
            var history = (settings.ConfigHistory ?? new List<SettingsHistoryEntry>()).AsEnumerable().Reverse()
                .Concat((settings.ConfigRedoHistory ?? new List<SettingsHistoryEntry>()).AsEnumerable().Reverse());
            foreach (SettingsHistoryEntry entry in history)
            {
                if (entry == null || entry.Snapshot == null) continue;
                // Each candidate comes from one complete allocation. Never combine records from separate snapshots.
                var candidates = (entry.Snapshot.Mp4SegmentManifests ?? new List<Mp4SegmentManifest>())
                    .Concat(Groups(entry.Snapshot.SavedDiscs).Select(FromCompleteFiles).Where(item => item != null)).ToList();
                foreach (var group in unresolved.ToList())
                {
                    var candidate = candidates.FirstOrDefault(item => Matches(item, group.Key, group));
                    if (candidate == null) continue;
                    changed |= Store(settings.Mp4SegmentManifests, candidate.Clone());
                    unresolved.Remove(group);
                }
                if (unresolved.Count == 0) break;
            }
            return changed;
        }

        private static bool Store(List<Mp4SegmentManifest> manifests, Mp4SegmentManifest manifest)
        {
            string key = Key(manifest.SourcePath, manifest.DestinationName);
            int index = manifests.FindIndex(item => item != null &&
                string.Equals(Key(item.SourcePath, item.DestinationName), key, StringComparison.OrdinalIgnoreCase));
            if (index < 0) { manifests.Add(manifest); return true; }
            if (manifests[index].ContentEquals(manifest)) return false;
            manifests[index] = manifest;
            return true;
        }
    }
}
