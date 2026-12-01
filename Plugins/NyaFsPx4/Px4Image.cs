using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace NyaFsPx4
{
    /// <summary>
    /// PX4 firmware package (`.px4`). The file is a JSON manifest, not a binary
    /// container:
    ///
    /// {
    ///   "magic": "PX4FWv2",
    ///   "board_id": 41777, "board_revision": 0, "mav_autopilot": 12,
    ///   "version": "2.0", "summary": "...", "description": "...",
    ///   "build_time": ..., "git_identity": "...", "git_hash": "...",
    ///   "image_size": 40688, "image_maxsize": 61440,
    ///   "image": "&lt;base64 of zlib-compressed firmware&gt;",
    ///   "parameter_xml_size": 55210, "parameter_xml": "&lt;base64 zlib XML&gt;",
    ///   "airframe_xml_size": 154,  "airframe_xml": "&lt;base64 zlib XML&gt;"
    /// }
    ///
    /// The `image` field inflates to an ARM Cortex-M firmware (vector table
    /// first), the two XML fields to parameter/airframe descriptions.
    /// </summary>
    public sealed class Px4Image
    {
        public const string Magic = "PX4FWv2";
        public const int MaxSize = 32 * 1024 * 1024;

        public readonly bool Correct;
        public readonly string MagicName;
        public readonly int BoardId;
        public readonly int BoardRevision;
        public readonly int MavAutopilot;
        public readonly string Version;
        public readonly string Summary;
        public readonly string Description;
        public readonly string GitIdentity;
        public readonly string GitHash;
        public readonly long BuildTime;
        public readonly int ImageSize;
        public readonly int ImageMaxSize;
        public readonly int ParameterXmlSize;
        public readonly int AirframeXmlSize;
        public readonly byte[] Image;
        public readonly byte[] ParameterXml;
        public readonly byte[] AirframeXml;

        private Px4Image(JsonElement Root, byte[] Image, byte[] ParameterXml, byte[] AirframeXml)
        {
            this.Image = Image;
            this.ParameterXml = ParameterXml;
            this.AirframeXml = AirframeXml;

            MagicName = GetString(Root, "magic");
            BoardId = GetInt(Root, "board_id");
            BoardRevision = GetInt(Root, "board_revision");
            MavAutopilot = GetInt(Root, "mav_autopilot");
            Version = GetString(Root, "version");
            Summary = GetString(Root, "summary");
            Description = GetString(Root, "description");
            GitIdentity = GetString(Root, "git_identity");
            GitHash = GetString(Root, "git_hash");
            BuildTime = GetLong(Root, "build_time");
            ImageSize = GetInt(Root, "image_size");
            ImageMaxSize = GetInt(Root, "image_maxsize");
            ParameterXmlSize = GetInt(Root, "parameter_xml_size");
            AirframeXmlSize = GetInt(Root, "airframe_xml_size");
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data, false) != null;

        public static Px4Image TryParse(byte[] Data, bool Decode = true)
        {
            if ((Data == null) || (Data.Length < 32) || (Data.Length > MaxSize))
                return null;

            var Start = SkipSpace(Data);
            if ((Start >= Data.Length) || (Data[Start] != (byte)'{'))
                return null;

            // Cheap gate before paying for a full JSON parse.
            var HeadLength = Math.Min(Data.Length - Start, 4096);
            var Head = Encoding.ASCII.GetString(Data, Start, HeadLength);
            if (!Head.Contains(Magic, StringComparison.Ordinal))
                return null;

            JsonDocument Document;
            try
            {
                Document = JsonDocument.Parse(new ReadOnlyMemory<byte>(Data, Start, Data.Length - Start));
            }
            catch
            {
                return null;
            }

            using (Document)
            {
                var Root = Document.RootElement;
                if (Root.ValueKind != JsonValueKind.Object)
                    return null;
                if (GetString(Root, "magic") != Magic)
                    return null;

                byte[] Image = null;
                byte[] Parameters = null;
                byte[] Airframes = null;

                if (Decode)
                {
                    Image = DecodeField(Root, "image");
                    Parameters = DecodeField(Root, "parameter_xml");
                    Airframes = DecodeField(Root, "airframe_xml");

                    if ((Image == null) || (Image.Length == 0))
                        return null;
                }

                return new Px4Image(Root.Clone(), Image, Parameters, Airframes);
            }
        }

        /// <summary>base64 -> bytes, then zlib inflate when the blob looks compressed.</summary>
        private static byte[] DecodeField(JsonElement Root, string Name)
        {
            var Value = GetString(Root, Name);
            if (String.IsNullOrEmpty(Value))
                return null;

            byte[] Raw;
            try
            {
                Raw = Convert.FromBase64String(Value);
            }
            catch
            {
                return null;
            }

            return Inflate(Raw) ?? Raw;
        }

        private static byte[] Inflate(byte[] Data)
        {
            if ((Data.Length < 2) || (Data[0] != 0x78))
                return null;

            try
            {
                using (var Input = new MemoryStream(Data))
                using (var Zlib = new ZLibStream(Input, CompressionMode.Decompress))
                using (var Output = new MemoryStream())
                {
                    Zlib.CopyTo(Output);
                    return Output.ToArray();
                }
            }
            catch
            {
                return null;
            }
        }

        private static int SkipSpace(byte[] Data)
        {
            var Position = 0;
            if ((Data.Length >= 3) && (Data[0] == 0xEF) && (Data[1] == 0xBB) && (Data[2] == 0xBF))
                Position = 3;
            while ((Position < Data.Length) && ((Data[Position] == ' ') || (Data[Position] == '\t') ||
                (Data[Position] == '\r') || (Data[Position] == '\n')))
                Position++;
            return Position;
        }

        private static string GetString(JsonElement Root, string Name)
        {
            if (!Root.TryGetProperty(Name, out var Value) || (Value.ValueKind != JsonValueKind.String))
                return null;
            return Value.GetString();
        }

        private static int GetInt(JsonElement Root, string Name)
        {
            if (!Root.TryGetProperty(Name, out var Value) || (Value.ValueKind != JsonValueKind.Number))
                return 0;
            return Value.TryGetInt32(out var Result) ? Result : 0;
        }

        private static long GetLong(JsonElement Root, string Name)
        {
            if (!Root.TryGetProperty(Name, out var Value) || (Value.ValueKind != JsonValueKind.Number))
                return 0;
            return Value.TryGetInt64(out var Result) ? Result : 0;
        }
    }
}
