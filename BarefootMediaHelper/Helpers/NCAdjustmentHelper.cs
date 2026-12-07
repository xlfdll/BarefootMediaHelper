using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using Xlfdll.Collections;
using Xlfdll.Diagnostics;

namespace BarefootMediaHelper
{
    public static class NCAdjustmentHelper
    {
        public static async Task ExecuteNCAdjustments
            (String sourceFileName, String outputFileName,
            IEnumerable<NCAdjustment> adjustments)
        {
            // FFProbe - Detect source video properties, so that inserted clips can be normalized to match the source
            Dictionary<String, String> sourceVideoProperties = await NCAdjustmentHelper.ProbeEntriesAsync
                (sourceFileName, "v:0", "stream=width,height,r_frame_rate,sample_aspect_ratio");
            Dictionary<String, String> sourceAudioProperties = await NCAdjustmentHelper.ProbeEntriesAsync
                (sourceFileName, "a:0", "stream=sample_rate,channel_layout");

            if (!sourceVideoProperties.ContainsKey("width") || !sourceVideoProperties.ContainsKey("height"))
            {
                throw new InvalidDataException("Unexpected source video format detection error occurred.");
            }

            TimeSpan sourceDuration = await NCAdjustmentHelper.ProbeDurationAsync(sourceFileName);

            String width = sourceVideoProperties["width"];
            String height = sourceVideoProperties["height"];
            String frameRate = sourceVideoProperties.GetValueOrDefault("r_frame_rate", "0/0");
            String sampleAspectRatio = sourceVideoProperties.GetValueOrDefault("sample_aspect_ratio", "1:1");

            if (frameRate == "0/0")
            {
                frameRate = null;
            }
            if (sampleAspectRatio == "N/A" || sampleAspectRatio.StartsWith("0:"))
            {
                sampleAspectRatio = "1:1";
            }

            // Colons are option separators in filter graphs
            sampleAspectRatio = sampleAspectRatio.Replace(":", "/");

            Boolean hasAudio = sourceAudioProperties.ContainsKey("sample_rate");
            String sampleRate = hasAudio ? sourceAudioProperties["sample_rate"] : null;
            String channelLayout = sourceAudioProperties.GetValueOrDefault("channel_layout", "stereo");

            if (channelLayout == "unknown" || channelLayout == "N/A")
            {
                channelLayout = "stereo";
            }

            // Removal ranges are merged and combined with clip insertions to get the ordered output segments
            List<Tuple<String, TimeSpan, TimeSpan>> segments = NCAdjustmentHelper.BuildSegments(sourceDuration, adjustments);

            if (segments.Count == 0)
            {
                throw new OperationCanceledException("No content left after adjustments.");
            }

            // FFMPEG - Build a single filter graph that trims, normalizes and concatenates all segments in one pass
            // Item1 is the input arguments, Item2 is the filter graph
            Tuple<String, String> filterGraph = await NCAdjustmentHelper.BuildFilterGraphAsync
                (sourceFileName, segments,
                width, height, frameRate, sampleAspectRatio,
                hasAudio, sampleRate, channelLayout);

            String outputFileExtension = Path.GetExtension(outputFileName).ToLowerInvariant();

            StringBuilder sb = new StringBuilder();

            sb.Append(filterGraph.Item1);
            sb.Append($"-filter_complex \"{filterGraph.Item2}\" ");
            sb.Append("-map \"[vout]\" ");

            if (hasAudio)
            {
                sb.Append("-map \"[aout]\" -acodec aac -ab 320k ");
            }

            // High quality encoding to preserve source quality as much as possible
            sb.Append("-vcodec libx264 -preset slower -profile:v high -pix_fmt yuv420p -crf 12 ");
            // Chapters from the source no longer match the adjusted timeline
            sb.Append("-map_chapters -1 ");

            if (outputFileExtension == ".mp4" || outputFileExtension == ".m4v" || outputFileExtension == ".mov")
            {
                sb.Append("-movflags +faststart ");
            }

            sb.Append("-y ");
            sb.Append($"\"{outputFileName}\"");

            using (RedirectedProcess process = new RedirectedProcess(ToolPaths.FFMPEGPath, sb.ToString()))
            {
                App.LogViewModel.RedirectedProcess = process;

                await process.StartAsync();
            }
        }

        private static List<Tuple<String, TimeSpan, TimeSpan>> BuildSegments
            (TimeSpan sourceDuration, IEnumerable<NCAdjustment> adjustments)
        {
            // Removal ranges are merged and clamped, then subtracted from the source timeline to get the kept ranges
            // All positions refer to the original source timeline
            List<Tuple<TimeSpan, TimeSpan>> keptRanges = NCAdjustmentHelper.GetKeptRanges
                (sourceDuration, adjustments.OfType<NCRemoveRangeAdjustment>());

            // Clips inserted at the same position keep the order they were added
            List<NCInsertClipAdjustment> insertions = adjustments
                .OfType<NCInsertClipAdjustment>()
                .Select((adjustment, index) => new { Adjustment = adjustment, Index = index })
                .OrderBy(item => item.Adjustment.StartPosition)
                .ThenBy(item => item.Index)
                .Select(item => item.Adjustment)
                .ToList();

            // Each segment is either a source range (Item1 is null) or an inserted clip (Item1 is the clip file name)
            List<Tuple<String, TimeSpan, TimeSpan>> segments = new List<Tuple<String, TimeSpan, TimeSpan>>();
            Int32 insertionIndex = 0;

            foreach (Tuple<TimeSpan, TimeSpan> range in keptRanges)
            {
                TimeSpan cursor = range.Item1;

                // Clips positioned inside a removed range are inserted at the cut point
                while (insertionIndex < insertions.Count && insertions[insertionIndex].StartPosition < range.Item2)
                {
                    TimeSpan position = insertions[insertionIndex].StartPosition > cursor
                        ? insertions[insertionIndex].StartPosition
                        : cursor;

                    if (position > cursor)
                    {
                        segments.Add(new Tuple<String, TimeSpan, TimeSpan>(null, cursor, position));

                        cursor = position;
                    }

                    segments.Add(new Tuple<String, TimeSpan, TimeSpan>(insertions[insertionIndex].NewClipFilePath, TimeSpan.Zero, TimeSpan.Zero));

                    insertionIndex++;
                }

                if (range.Item2 > cursor)
                {
                    segments.Add(new Tuple<String, TimeSpan, TimeSpan>(null, cursor, range.Item2));
                }
            }

            // Clips positioned at or beyond the end of the remaining source are appended
            for (; insertionIndex < insertions.Count; insertionIndex++)
            {
                segments.Add(new Tuple<String, TimeSpan, TimeSpan>(insertions[insertionIndex].NewClipFilePath, TimeSpan.Zero, TimeSpan.Zero));
            }

            return segments;
        }

        private static async Task<Tuple<String, String>> BuildFilterGraphAsync
            (String sourceFileName, List<Tuple<String, TimeSpan, TimeSpan>> segments,
            String width, String height, String frameRate, String sampleAspectRatio,
            Boolean hasAudio, String sampleRate, String channelLayout)
        {
            StringBuilder inputs = new StringBuilder();
            StringBuilder filters = new StringBuilder();
            StringBuilder concatInputs = new StringBuilder();
            Int32 inputIndex = 1;

            inputs.Append($"-i \"{sourceFileName}\" ");

            String audioFormatFilter = hasAudio
                ? $"aresample={sampleRate},aformat=sample_fmts=fltp:sample_rates={sampleRate}:channel_layouts={channelLayout}"
                : null;

            for (Int32 i = 0; i < segments.Count; i++)
            {
                Tuple<String, TimeSpan, TimeSpan> segment = segments[i];

                if (segment.Item1 == null)
                {
                    String start = NCAdjustmentHelper.ToFFMPEGSeconds(segment.Item2);
                    String end = NCAdjustmentHelper.ToFFMPEGSeconds(segment.Item3);

                    filters.Append($"[0:v:0]trim=start={start}:end={end},setpts=PTS-STARTPTS,setsar={sampleAspectRatio},format=yuv420p[v{i}];");

                    if (hasAudio)
                    {
                        filters.Append($"[0:a:0]atrim=start={start}:end={end},asetpts=PTS-STARTPTS,{audioFormatFilter}[a{i}];");
                    }
                }
                else
                {
                    inputs.Append($"-i \"{segment.Item1}\" ");

                    filters.Append($"[{inputIndex}:v:0]scale={width}:{height}:force_original_aspect_ratio=decrease,"
                        + $"pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,setsar={sampleAspectRatio},"
                        + (frameRate != null ? $"fps={frameRate}," : String.Empty)
                        + $"format=yuv420p,setpts=PTS-STARTPTS[v{i}];");

                    if (hasAudio)
                    {
                        Dictionary<String, String> clipAudioProperties = await NCAdjustmentHelper.ProbeEntriesAsync
                            (segment.Item1, "a:0", "stream=sample_rate");

                        if (clipAudioProperties.ContainsKey("sample_rate"))
                        {
                            filters.Append($"[{inputIndex}:a:0]asetpts=PTS-STARTPTS,{audioFormatFilter}[a{i}];");
                        }
                        else
                        {
                            // Clips without audio are filled with silence to keep audio and video in sync
                            String clipDuration = NCAdjustmentHelper.ToFFMPEGSeconds
                                (await NCAdjustmentHelper.ProbeDurationAsync(segment.Item1));

                            filters.Append($"anullsrc=r={sampleRate}:cl={channelLayout},atrim=duration={clipDuration},{audioFormatFilter}[a{i}];");
                        }
                    }

                    inputIndex++;
                }

                concatInputs.Append(hasAudio ? $"[v{i}][a{i}]" : $"[v{i}]");
            }

            filters.Append($"{concatInputs}concat=n={segments.Count}:v=1:a={(hasAudio ? 1 : 0)}[vout]{(hasAudio ? "[aout]" : String.Empty)}");

            return new Tuple<String, String>(inputs.ToString(), filters.ToString());
        }

        private static List<Tuple<TimeSpan, TimeSpan>> GetKeptRanges
            (TimeSpan sourceDuration, IEnumerable<NCRemoveRangeAdjustment> removals)
        {
            List<Tuple<TimeSpan, TimeSpan>> keptRanges = new List<Tuple<TimeSpan, TimeSpan>>();
            TimeSpan cursor = TimeSpan.Zero;

            foreach (NCRemoveRangeAdjustment removal in removals.OrderBy(item => item.StartPosition))
            {
                TimeSpan start = removal.StartPosition < TimeSpan.Zero ? TimeSpan.Zero : removal.StartPosition;
                TimeSpan end = removal.EndPosition > sourceDuration ? sourceDuration : removal.EndPosition;

                if (end <= start || end <= cursor)
                {
                    continue;
                }

                // Overlapping removal ranges are merged
                if (start > cursor)
                {
                    keptRanges.Add(new Tuple<TimeSpan, TimeSpan>(cursor, start));
                }

                cursor = end;
            }

            if (sourceDuration > cursor)
            {
                keptRanges.Add(new Tuple<TimeSpan, TimeSpan>(cursor, sourceDuration));
            }

            return keptRanges;
        }

        private static async Task<Dictionary<String, String>> ProbeEntriesAsync
            (String fileName, String streamSpecifier, String entries)
        {
            String arguments = "-v error "
                + (streamSpecifier != null ? $"-select_streams {streamSpecifier} " : String.Empty)
                + $"-show_entries {entries} -of default=noprint_wrappers=1 \"{fileName}\"";

            String output = null;

            using (RedirectedProcess process = new RedirectedProcess(ToolPaths.FFProbePath, arguments))
            {
                await Task.Run(() =>
                {
                    process.Start();

                    output = process.StandardOutput.ReadToEnd();

                    process.WaitForExit();
                });
            }

            Dictionary<String, String> result = new Dictionary<String, String>();

            foreach (String line in output.Split(new Char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                Int32 separatorIndex = line.IndexOf('=');

                String value = line.Substring(separatorIndex + 1).Trim();

                // Empty values are treated as missing entries
                if (separatorIndex > 0 && !String.IsNullOrEmpty(value))
                {
                    result[line.Substring(0, separatorIndex).Trim()] = value;
                }
            }

            return result;
        }

        private static async Task<TimeSpan> ProbeDurationAsync(String fileName)
        {
            Dictionary<String, String> formatProperties = await NCAdjustmentHelper.ProbeEntriesAsync
                (fileName, null, "format=duration");

            if (formatProperties.TryGetValue("duration", out String duration)
                && Double.TryParse(duration, NumberStyles.Float, CultureInfo.InvariantCulture, out Double seconds))
            {
                return TimeSpan.FromSeconds(seconds);
            }
            else
            {
                throw new InvalidDataException($"Unexpected duration detection error occurred ({Path.GetFileName(fileName)}).");
            }
        }

        private static String ToFFMPEGSeconds(TimeSpan timeSpan)
        {
            return timeSpan.TotalSeconds.ToString("0.000###", CultureInfo.InvariantCulture);
        }
    }
}