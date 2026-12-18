using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using WzComparerR2.WzLib.Utilities;

namespace WzComparerR2.WzLib
{
    public class Wz_Image
    {
        public Wz_Image(string name, int size, int cs32, uint hashOff, uint hashPos, IMapleStoryFile wz_f)
        {
            this.Name = name;
            this.WzFile = wz_f;
            this.Size = size;
            this.Checksum = cs32;
            this.HashedOffset = hashOff;
            this.HashedOffsetPosition = hashPos;
            this.Node = new Wz_ImageNode(name, this);

            this.extr = false;
            this.chec = false;
            this.checEnc = false;
        }

        private bool extr;
        private bool chec;
        private bool checEnc;
        private Stream stream;
        private Wz_CryptoKeyType encType;
        private List<MinorPatchEntry> minorPatches;
        private bool patchOnly;

        /// <summary>Whether this img was newly created by a minor patch (it has no entity in the original file, and its content comes only from the patch).</summary>
        public bool IsPatchOnly => this.patchOnly;

        internal void MarkAsPatchOnly()
        {
            this.patchOnly = true;
        }

        private sealed class MinorPatchEntry
        {
            public string[] Path;
            public Wz_Node Source; // null for removal entries
        }

        /// <summary>
        /// Number of override/removal entries added by the minor patch (Data.wz).
        /// </summary>
        public int MinorPatchCount => this.minorPatches?.Count ?? 0;

        /// <summary>
        /// Registers a minor patch entry. It is applied automatically when the img is extracted (including re-extraction).
        /// If the img is already extracted, the entry is applied immediately.
        /// </summary>
        /// <param name="propertyPath">Property path inside the img.</param>
        /// <param name="source">Patch source node. It is deep-copied when applied. Not used when <paramref name="remove"/> is true.</param>
        /// <param name="remove">If true, removes the node at <paramref name="propertyPath"/>.</param>
        public void AddMinorPatch(string[] propertyPath, Wz_Node source, bool remove = false)
        {
            if (propertyPath == null || propertyPath.Length == 0)
                throw new ArgumentException("propertyPath is empty.", nameof(propertyPath));
            if (!remove && source == null)
                throw new ArgumentNullException(nameof(source));

            var entry = new MinorPatchEntry { Path = propertyPath, Source = remove ? null : source };
            (this.minorPatches ??= new List<MinorPatchEntry>()).Add(entry);
            if (this.extr)
            {
                ApplyMinorPatch(this.Node, entry);
            }
        }

        private void ApplyMinorPatches()
        {
            if (this.minorPatches == null)
                return;
            foreach (var entry in this.minorPatches)
            {
                ApplyMinorPatch(this.Node, entry);
            }
        }

        private static void ApplyMinorPatch(Wz_Node root, MinorPatchEntry entry)
        {
            string[] path = entry.Path;
            string name = path[path.Length - 1];

            if (entry.Source == null)
            {
                // Removal: does nothing if the node does not exist
                Wz_Node parent = root;
                for (int i = 0; i < path.Length - 1 && parent != null; i++)
                {
                    parent = parent.Nodes[path[i]];
                }
                Wz_Node victim = parent?.Nodes[name];
                if (victim != null)
                {
                    parent.Nodes.Remove(victim);
                }
                return;
            }

            Wz_Node cursor = root;
            for (int i = 0; i < path.Length - 1; i++)
            {
                cursor = cursor.Nodes[path[i]] ?? cursor.Nodes.Add(path[i]);
            }

            var copy = (Wz_Node)entry.Source.Clone();
            copy.Text = name;

            Wz_Node target = cursor.Nodes[name];
            if (target == null)
            {
                cursor.Nodes.Add(copy);
            }
            else
            {
                target.Value = copy.Value;
                target.Nodes.Clear();
                foreach (Wz_Node child in copy.Nodes.ToList())
                {
                    target.Nodes.Add(child);
                }
            }
        }

        public string Name { get; set; }
        public IMapleStoryFile WzFile { get; set; }
        public int Size { get; set; }
        public int Checksum { get; set; }
        public uint HashedOffset { get; set; }
        public uint HashedOffsetPosition { get; set; }
        public long Offset { get; set; }
        
        public Wz_Node Node { get; private set; }

        public Wz_Node OwnerNode { get; set; }

        public bool IsChecksumChecked
        {
            get { return this.chec; }
            internal set { this.chec = value; }
        }

        public bool IsLuaImage
        {
            get { return this.Name.EndsWith(".lua"); }
        }

        public IWzDecrypter EncKeys
        {
            get
            {
                var crypto = this.WzFile.WzStructure.encryption;
                if (this.checEnc && this.encType != default)
                {
                    return crypto.GetKeys(this.encType);
                }
                return crypto.Pkg1Keys;
            }
        }

        public bool TryExtract()
        {
            Exception ex;
            return TryExtract(out ex);
        }

        public bool TryExtract(out Exception e)
        {
            if (this.patchOnly)
            {
                // An img with no entity: if not yet extracted, build its content from the patch only.
                if (!this.extr)
                {
                    this.extr = true;
                    this.ApplyMinorPatches();
                }
                e = null;
                return true;
            }
            if (!this.extr)
            {
                if (this.stream == null)
                {
                    this.stream = this.OpenRead();
                }

                bool disabledChec = this.WzFile?.WzStructure?.ImgCheckDisabled ?? false;
                if (!disabledChec && !this.chec)
                {
                    if (this.Checksum != this.CalcCheckSum(this.stream))
                    {
                        e = new ArgumentException("checksum error");
                        return false;
                    }
                    this.chec = true;
                }

                if (TextImageReaderV1.PreCheck(this.stream))
                {
                    try
                    {
                        lock (this.WzFile.ReadLock)
                        {
                            this.stream.Position = 0;
                            var reader = new WzStreamReader(this.stream);
                            TextImageReaderV1.ExtractImg(reader, this.Node);
                            this.extr = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        e = ex;
                        this.Unextract();
                        return false;
                    }
                }
                else if (TextImageReaderV2.PreCheck(this.stream))
                {
                    try
                    {
                        lock (this.WzFile.ReadLock)
                        {
                            this.stream.Position = 0;
                            var reader = new WzStreamReader(this.stream);
                            TextImageReaderV2.ExtractImg(reader, this.Node);
                            this.extr = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        e = ex;
                        this.Unextract();
                        return false;
                    }
                }
                else
                {
                    if (!this.checEnc)
                    {
                        if (!this.IsLuaImage)
                        {
                            try
                            {
                                this.TryDetectEnc();
                                if (!this.checEnc)
                                {
                                    e = null;
                                    return false;
                                }
                            }
                            catch (Exception ex)
                            {
                                e = ex;
                                this.Unextract();
                                return false;
                            }
                        }
                    }

                    try
                    {
                        lock (this.WzFile.ReadLock)
                        {
                            var reader = new WzBinaryReader(this.stream, true);
                            reader.BaseStream.Position = 0;

                            if (!this.IsLuaImage)
                            {
                                ExtractImg(reader, this.Node);
                            }
                            else
                            {
                                ExtractLua(reader);
                            }
                            this.extr = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        e = ex;
                        this.Unextract();
                        return false;
                    }
                }

                this.ApplyMinorPatches();
            }
            e = null;
            return true;
        }

        public void Unextract()
        {
            this.extr = false;
            if (this.stream != null)
            {
                this.stream.Dispose();
                this.stream = null;
            }
            this.Node.Nodes.Clear();
        }

        public virtual int CalcCheckSum(Stream stream)
        {
            lock (this.WzFile.ReadLock)
            {
                stream.Position = 0;
                int cs = 0;
                int size = this.Size;
                var buffer = ArrayPool<byte>.Shared.Rent(4096);

                try
                {
                    int count;
                    while ((count = stream.Read(buffer, 0, Math.Min(size, buffer.Length))) > 0)
                    {
                        cs += MathHelper.SumBytes(buffer.AsSpan(0, count));
                        size -= count;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                if (size > 0)
                {
                    throw new EndOfStreamException();
                }
                return cs;
            }
        }

        public virtual Stream OpenRead()
        {
            if (this.patchOnly)
            {
                throw new NotSupportedException("An img added by a minor patch has no data stream: " + this.Name);
            }
            if (this.stream == null)
            {
                this.stream = new PartialStream(this.WzFile.FileStream, this.Offset, this.Size, true);
            }
            return this.stream;
        }

        private void ExtractImg(WzBinaryReader reader, Wz_Node parent)
        {
            int entries;
            string tag = reader.ReadImageObjectTypeName(this.EncKeys);
            switch (tag)
            {
                case "Property":
                    reader.SkipBytes(2);
                    entries = reader.ReadCompressedInt32();
                    for (int i = 0; i < entries; i++)
                    {
                        ExtractValue(reader, parent);
                    }
                    break;

                case "Shape2D#Vector2D":
                    parent.Value = new Wz_Vector(reader.ReadCompressedInt32(), reader.ReadCompressedInt32());
                    break;

                case "Canvas":
                    reader.SkipBytes(1);
                    if (reader.ReadByte() == 0x01)
                    {
                        // read a mini Property
                        reader.SkipBytes(2);
                        entries = reader.ReadCompressedInt32();
                        for (int i = 0; i < entries; i++)
                        {
                            ExtractValue(reader, parent);
                        }
                    }
                    int w = reader.ReadCompressedInt32();
                    int h = reader.ReadCompressedInt32();
                    int form = reader.ReadCompressedInt32();
                    int scale = reader.ReadByte();
                    int pages = reader.ReadCompressedInt32(); // introduced in KMST 1186
                    int unknown1 = reader.ReadCompressedInt32(); // introduced in KMST1198
                    reader.SkipBytes(2); //TBD
                    int dataLen = reader.ReadInt32();
                    parent.Value = new Wz_Png(w, h, dataLen, (Wz_TextureFormat)form, scale, pages, unknown1, (uint)reader.BaseStream.Position, this);
                    reader.SkipBytes(dataLen);
                    break;

                case "Shape2D#Convex2D":
                    entries = reader.ReadCompressedInt32();
                    Wz_Vector[] points = new Wz_Vector[entries];
                    Wz_Node virtualNode = new Wz_Node();
                    for (int i = 0; i < entries; i++)
                    {
                        ExtractImg(reader, virtualNode);
                        if (virtualNode.Value is Wz_Vector point)
                        {
                            points[i] = point;
                        }
                        else
                        {
                            throw new Exception("Convex2D contains non vector2D items.");
                        }
                    }
                    parent.Value = new Wz_Convex(points);
                    break;

                case "Sound_DX8":
                    int soundDX8Ver = reader.ReadByte();
                    if (soundDX8Ver == 1) // introduced in KMST 1184
                    {
                        if (reader.ReadByte() == 0x01) // read sub property
                        {
                            reader.SkipBytes(2);
                            entries = reader.ReadCompressedInt32();
                            for (int i = 0; i < entries; i++)
                            {
                                ExtractValue(reader, parent);
                            }
                        }
                    }
                    dataLen = reader.ReadCompressedInt32();
                    int duration = reader.ReadCompressedInt32();
                    int soundDecl = reader.ReadByte();
                    var mediaType = new Interop.AM_MEDIA_TYPE();
                    mediaType.MajorType = new Guid(reader.ReadBytes(16));
                    mediaType.SubType = new Guid(reader.ReadBytes(16));
                    mediaType.FixedSizeSamples = reader.ReadByte() != 0;
                    mediaType.TemporalCompression = reader.ReadByte() != 0;
                    mediaType.FormatType = new Guid(reader.ReadBytes(16));
                    switch(soundDecl)
                    {
                        case 2:
                            int fmtExLen = reader.ReadCompressedInt32();
                            var fmtExData = reader.ReadBytes(fmtExLen);
                            mediaType.CbFormat = (uint)fmtExLen;
                            
                            if (!this.TryDecryptWaveFormatEx(fmtExData, out Interop.WAVEFORMATEX waveFormatEx))
                            {
                                throw new Exception($"Failed to parse WAVEFORMATEX struct at offset {this.Offset}+{reader.BaseStream.Position}.");
                            }
                            switch (waveFormatEx.FormatTag)
                            {
                                case Interop.WAVE_FORMAT_PCM:
                                    mediaType.PbFormat = waveFormatEx;
                                    break;

                                case Interop.WAVE_FORMAT_MPEGLAYER3:
                                    if (fmtExLen == Interop.MPEGLAYER3WAVEFORMAT_SIZE)
                                    {
                                        mediaType.PbFormat = MemoryMarshal.Read<Interop.MPEGLAYER3WAVEFORMAT>(fmtExData);
                                    }
                                    else
                                    {
                                        // workaround for KMST1185
                                        mediaType.PbFormat = new Interop.MPEGLAYER3WAVEFORMAT
                                        {
                                            Wfx = waveFormatEx
                                        };
                                    }
                                    break;

                                default:
                                    throw new Exception($"Unknown WAVEFORMATEX.FormatTag {waveFormatEx.FormatTag} at offset {this.Offset}+{reader.BaseStream.Position}.");
                            }
                            break;
                    }
                    parent.Value = new Wz_Sound((uint)reader.BaseStream.Position, dataLen, duration, mediaType, this);
                    reader.SkipBytes(dataLen);
                    break;

                case "UOL":
                    reader.SkipBytes(1);
                    parent.Value = new Wz_Uol(reader.ReadImageString(this.EncKeys));
                    break;

                case "RawData": // introduced in GMS v243
                    int rawDataVer = reader.ReadByte();
                    if (rawDataVer == 1) // introduced in KMST 1177
                    {
                        if (reader.ReadByte() == 0x01) // read sub property
                        {
                            reader.SkipBytes(2);
                            entries = reader.ReadCompressedInt32();
                            for (int i = 0; i < entries; i++)
                            {
                                ExtractValue(reader, parent);
                            }
                        }
                    }
                    int rawDataLen = reader.ReadCompressedInt32();
                    parent.Value = new Wz_RawData((uint)reader.BaseStream.Position, rawDataLen, this);
                    reader.SkipBytes(rawDataLen);
                    break;

                case "Canvas#Video": // introduced in KMST v1181
                    reader.SkipBytes(1);
                    if (reader.ReadByte() == 0x01) // introduced in KMST 1188, read sub property
                    {
                        reader.SkipBytes(2);
                        entries = reader.ReadCompressedInt32();
                        for (int i = 0; i < entries; i++)
                        {
                            ExtractValue(reader, parent);
                        }
                    }
                    int unknown = reader.ReadByte();
                    int videoLen = reader.ReadCompressedInt32();
                    parent.Value = new Wz_Video((uint)reader.BaseStream.Position, videoLen, this);
                    reader.SkipBytes(videoLen);
                    break;

                default:
                    throw new Exception("unknown wz tag: " + tag);
            }
        }

        private void TryDetectEnc()
        {
            this.encType = default;
            this.checEnc = false;

            var wzsEncType = this.WzFile.WzStructure.encryption.Pkg1EncType;
            if (wzsEncType != default)
            {
                if (this.IsIllegalTag(wzsEncType))
                {
                    this.encType = wzsEncType;
                    this.checEnc = true;
                    return;
                }
            }

            foreach (var enc in new[] {
                Wz_CryptoKeyType.BMS,
                Wz_CryptoKeyType.KMS,
                Wz_CryptoKeyType.GMS,
            })
            {
                if (this.IsIllegalTag(enc))
                {
                    this.encType = enc;
                    this.checEnc = true;
                    return;
                }
            }
        }

        private bool IsIllegalTag(Wz_CryptoKeyType keyType)
        {
            this.stream.Position = 0;
            var reader = new WzBinaryReader(this.stream, false);
            var encKey = this.WzFile.WzStructure.encryption.GetKeys(keyType);
            switch (reader.ReadImageObjectTypeName(encKey))
            {
                case "Property":
                case "Shape2D#Vector2D":
                case "Canvas":
                case "Shape2D#Convex2D":
                case "Sound_DX8":
                case "UOL":
                case "RawData":
                    return true;
                default:
                    return false;
            }
        }

        private void ExtractValue(WzBinaryReader reader, Wz_Node parent)
        {
            parent = parent.Nodes.Add(reader.ReadImageString(this.EncKeys));
            byte flag = reader.ReadByte();
            switch (flag)
            {
                case 0x00:
                    parent.Value = null;
                    break;

                case 0x02:
                    parent.Value = reader.ReadInt16();
                    break;

                case 0x03:
                    parent.Value = reader.ReadCompressedInt32();
                    break;

                case 0x0B:
                    parent.Value = reader.ReadInt16() != 0;
                    break;

                case 0x04:
                    parent.Value = reader.ReadCompressedSingle();
                    break;

                case 0x05:
                    parent.Value = reader.ReadDouble();
                    break;

                case 0x08:
                    parent.Value = reader.ReadImageString(this.EncKeys);
                    break;

                case 0x09:
                    int objDataLen = reader.ReadInt32();
                    long eob = reader.BaseStream.Position + objDataLen;
                    this.ExtractImg(reader, parent);
                    if (reader.BaseStream.Position != eob)
                    {
                        throw new Exception($"Object is not fully loaded at offset {this.Offset}+{reader.BaseStream.Position}.");
                    }
                    break;

                case 0x13:
                    parent.Value = reader.ReadCompressedUInt32();
                    break;

                case 0x14:
                    parent.Value = reader.ReadCompressedInt64();
                    break;

                default:
                    throw new Exception($"Unknown value type {flag} at offset {this.Offset}+{reader.BaseStream.Position}.");
            }
        }

        private bool TryDecryptWaveFormatEx(Span<byte> data, out Interop.WAVEFORMATEX waveFormatEx)
        {
            // GMSv256: wz uses different keys on property name and waveFormatEx encryption.
            Span<byte> dataCopy = stackalloc byte[data.Length];
            foreach (var enc in new[] {
                Wz_CryptoKeyType.BMS,
                Wz_CryptoKeyType.KMS,
                Wz_CryptoKeyType.GMS,
            })
            {
                data.CopyTo(dataCopy);
                this.WzFile.WzStructure.encryption.GetKeys(enc).Decrypt(dataCopy);
                if (MemoryMarshal.TryRead(dataCopy, out waveFormatEx))
                {
                    if ((data.Length == waveFormatEx.CbSize + Interop.WAVEFORMATEX_SIZE)
                        // workaround for KMST1185, waveFormatEx only has 18 bytes but cbsize is also 18.
                        || (data.Length == waveFormatEx.CbSize && waveFormatEx.FormatTag == Interop.WAVE_FORMAT_MPEGLAYER3)
                        )
                    {
                        // copy back to the original buffer
                        dataCopy.CopyTo(data);
                        return true;
                    } 
                }
            }
            waveFormatEx = default;
            return false;
        }

        private void ExtractLua(WzBinaryReader reader)
        {
            while (reader.BaseStream.Position < reader.BaseStream.Length)
            {
                var flag = reader.ReadByte();

                switch (flag)
                {
                    case 0x01:
                        ExtractLuaValue(reader, this.Node);
                        break;

                    default:
                        throw new Exception($"Unknown Lua flag {flag} at Offset {this.Offset}+{reader.BaseStream.Position}.");
                }
            }
        }

        private void ExtractLuaValue(WzBinaryReader reader, Wz_Node parent)
        {
            int len = reader.ReadCompressedInt32();
            byte[] data = reader.ReadBytes(len);
            if (!this.checEnc)
            {
                TryDetectLuaEnc(data);
            }
            this.EncKeys.Decrypt(data.AsSpan());
            string luaCode = Encoding.UTF8.GetString(data);
            parent.Value = luaCode;
        }

        private void TryDetectLuaEnc(byte[] luaBinary)
        {
            byte[] tempBuffer = new byte[Math.Min(luaBinary.Length, 64)];
            char[] tempStr = new char[tempBuffer.Length];

            //测试各种加密方式 判断符合度最高的
            int maxCharCount = 0;
            var maxCharEnc = Wz_CryptoKeyType.Unknown;

            foreach (var enc in new[] {
                Wz_CryptoKeyType.BMS,
                Wz_CryptoKeyType.KMS,
                Wz_CryptoKeyType.GMS,
            })
            {
                Buffer.BlockCopy(luaBinary, 0, tempBuffer, 0, tempBuffer.Length);

                this.WzFile.WzStructure.encryption.GetKeys(enc).Decrypt(tempBuffer.AsSpan());
                int count = Encoding.UTF8.GetChars(tempBuffer, 0, tempBuffer.Length, tempStr, 0);
                int asciiCount = tempStr.Take(count).Count(chr => 32 <= chr && chr <= 127);

                if (maxCharCount < asciiCount)
                {
                    maxCharEnc = enc;
                    maxCharCount = asciiCount;
                }
            }
            this.encType = maxCharEnc;
            this.checEnc = true;
        }

        internal class TextImageReaderV1
        {
            public static bool PreCheck(Stream stream)
            {
                ReadOnlySpan<byte> signatureBytes = "#Property"u8;
                if (stream.Length < signatureBytes.Length)
                {
                    return false;
                }

                stream.Position = 0;
                Span<byte> buffer = stackalloc byte[signatureBytes.Length];
                stream.ReadExactly(buffer);

                return buffer.SequenceEqual(signatureBytes);
            }

            public static void ExtractImg(WzStreamReader reader, Wz_Node parent)
            {
                reader.SkipLine();
                ReadProperty(reader, parent, true);
            }

            private static void ReadProperty(WzStreamReader reader, Wz_Node parent, bool isTopLevel = false)
            {
                while (!reader.EndOfStream)
                {
                    string line = reader.ReadLine();
                    string trimmedLine = line.Trim(' ', '\t', '\r');

                    if (string.IsNullOrEmpty(trimmedLine)) // skip empty line
                    {
                        continue;
                    }
                    else if (trimmedLine[0] == '#' || trimmedLine[0] == '\'' || trimmedLine[0] == '/')
                    {
                        continue;
                    }
                    else if (trimmedLine == "}" && !isTopLevel) // end property
                    {
                        return;
                    }

                    int equalSignIndex = FindUnescapedChar(trimmedLine, '=');
                    if (equalSignIndex < 0)
                        throw new FormatException($"Expected an unescaped '=' sign in property line '{trimmedLine}'.");
                    string key = Unescape(trimmedLine.Substring(0, equalSignIndex).Trim(' ', '\t', '\r'));
                    string stringVal = Unescape(trimmedLine.Substring(equalSignIndex + 1).Trim(' ', '\t', '\r'));

                    if (string.IsNullOrEmpty(stringVal))
                    {
                        parent.Nodes.Add(key);
                    }
                    else if (stringVal == "{") // start property
                    {
                        Wz_Node child = parent.Nodes.Add(key);
                        ReadProperty(reader, child, false);
                    }
                    else if (stringVal.StartsWith("!l", StringComparison.Ordinal)
                        && long.TryParse(stringVal.Substring(2), NumberStyles.Integer, CultureInfo.InvariantCulture, out long int64Value))
                    {
                        parent.Nodes.Add(key).Value = int64Value;
                    }
                    else if (stringVal.StartsWith("!s", StringComparison.Ordinal))
                    {
                        parent.Nodes.Add(key).Value = stringVal.Substring(2);
                    }
                    else if (stringVal.StartsWith("[UOL]", StringComparison.Ordinal))
                    {
                        parent.Nodes.Add(key).Value = new Wz_Uol(stringVal.Substring(5));
                    }
                    else if (int.TryParse(stringVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out int int32Value))
                    {
                        parent.Nodes.Add(key).Value = int32Value;
                    }
                    else if (float.TryParse(stringVal, NumberStyles.Float, CultureInfo.InvariantCulture, out float singleValue))
                    {
                        parent.Nodes.Add(key).Value = singleValue;
                    }
                    else
                    {
                        parent.Nodes.Add(key).Value = stringVal;
                    }
                }
            }

            private static int FindUnescapedChar(string value, char target)
            {
                bool escaped = false;
                for (int i = 0; i < value.Length; i++)
                {
                    if (escaped)
                    {
                        escaped = false;
                    }
                    else if (value[i] == '\\')
                    {
                        escaped = true;
                    }
                    else if (value[i] == target)
                    {
                        return i;
                    }
                }
                return -1;
            }

            private static string Unescape(string value)
            {
                StringBuilder result = new StringBuilder(value.Length);
                for (int i = 0; i < value.Length; i++)
                {
                    if (value[i] == '\\' && i + 1 < value.Length)
                    {
                        i++;
                    }
                    result.Append(value[i]);
                }
                return result.ToString();
            }
        }

        internal class TextImageReaderV2
        {
            public static bool PreCheck(Stream stream)
            {
                ReadOnlySpan<byte> signatureBytes = "Root"u8;
                if (stream.Length < signatureBytes.Length)
                {
                    return false;
                }

                stream.Position = 0;
                Span<byte> buffer = stackalloc byte[signatureBytes.Length];
                stream.ReadExactly(buffer);

                return buffer.SequenceEqual(signatureBytes);
            }

            public static void ExtractImg(WzStreamReader reader, Wz_Node parent)
            {
                ReadNode(reader, out int indent, out string name, out NodeType type, out object value);
                if (indent != 0 || name != "Root")
                {
                    throw new Exception($"Unknown top level node '{name}'.");
                }
                if (type != NodeType.Property)
                {
                    throw new Exception($"Unexpected top level node type '{type}'.");
                }

                Stack<Wz_Node> nodePath = new();
                nodePath.Push(parent);
                while (!reader.EndOfStream)
                {
                    ReadNode(reader, out indent, out name, out type, out value);
                    if (indent == 0)
                    {
                        throw new Exception($"More than one top level node '{name}' found.");
                    }
                    while (indent < nodePath.Count)
                    {
                        nodePath.Pop();
                    }
                    if (indent != nodePath.Count)
                    {
                        throw new Exception($"Unexpected indent {indent} when inserting node '{name}'.");
                    }
                    Wz_Node child = nodePath.Peek().Nodes.Add(name);
                    if (value != null)
                    {
                        child.Value = value;
                    }
                    if (type == NodeType.Property)
                    {
                        nodePath.Push(child);
                    }
                }
            }

            private static void ReadNode(WzStreamReader reader, out int indent, out string name, out NodeType type, out object value)
            {
                indent = reader.ReadRepeatChars('\t');
                name = reader.ReadUntilWhitespace();
                if (reader.ReadRepeatChars(' ') == 0)
                {
                    int nextChar = reader.Peek();
                    throw new FormatException($"Expect space char after node name but get {(char)nextChar}({nextChar}).");
                }
                string typeName = reader.ReadUntilWhitespace();
                if (!TryParseNodeType(typeName, out type))
                {
                    throw new FormatException($"Unknown type name {typeName}.");
                }
                switch (type)
                {
                    case NodeType.Canvas:
                    case NodeType.Sound:
                    case NodeType.Uol:
                    case NodeType.Convex:
                    case NodeType.Unknown:
                    case NodeType.RawData:
                        throw new NotSupportedException($"Text image node type {typeName} is not supported.");
                }
                if (reader.Peek() == '\t')
                {
                    reader.Read();
                    string valueStr;
                    switch (type)
                    {
                        default:
                        case NodeType.Empty:
                            reader.ReadLine();
                            value = null;
                            break;

                        case NodeType.I2:
                            valueStr = reader.ReadLine();
                            if (!short.TryParse(valueStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out short int16Value))
                                throw new FormatException($"Failed to parse I2 value {valueStr}.");
                            value = int16Value;
                            break;

                        case NodeType.I4:
                            valueStr = reader.ReadLine();
                            if (!int.TryParse(valueStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int int32Value))
                                throw new FormatException($"Failed to parse I4 value {valueStr}.");
                            value = int32Value;
                            break;

                        case NodeType.R4:
                            valueStr = reader.ReadLine();
                            if (!float.TryParse(valueStr, NumberStyles.Float, CultureInfo.InvariantCulture, out float singleValue))
                                throw new FormatException($"Failed to parse R4 value {valueStr}.");
                            value = singleValue;
                            break;

                        case NodeType.R8:
                            valueStr = reader.ReadLine();
                            if (!double.TryParse(valueStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double doubleValue))
                                throw new FormatException($"Failed to parse R8 value {valueStr}.");
                            value = doubleValue;
                            break;

                        case NodeType.I8:
                            valueStr = reader.ReadLine();
                            if (!long.TryParse(valueStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long int64Value))
                                throw new FormatException($"Failed to parse I8 value {valueStr}.");
                            value = int64Value;
                            break;

                        case NodeType.UI4:
                            valueStr = reader.ReadLine();
                            if (!uint.TryParse(valueStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint uint32Value))
                                throw new FormatException($"Failed to parse UI4 value {valueStr}.");
                            value = uint32Value;
                            break;

                        case NodeType.Bool:
                            valueStr = reader.ReadLine();
                            if (!short.TryParse(valueStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out short boolValue))
                                throw new FormatException($"Failed to parse BOOL value {valueStr}.");
                            value = boolValue != 0;
                            break;

                        case NodeType.String:
                            const string MultiLineStart = "<Multi-Line/>";
                            const string MultiLineEnd = "</Multi-Line>";
                            valueStr = reader.ReadLine();
                            if (valueStr == MultiLineStart)
                            {
                                StringBuilder sb = new StringBuilder();
                                while (!reader.EndOfStream)
                                {
                                    int strIndent = reader.ReadRepeatChars('\t', indent + 1);
                                    if (strIndent < indent + 1)
                                    {
                                        throw new FormatException($"Unexpected indent size {strIndent} for multiline string (should be {indent + 1}).");
                                    }
                                    valueStr = reader.ReadLine();
                                    if (valueStr.EndsWith(MultiLineEnd))
                                    {
                                        sb.Append(valueStr, 0, valueStr.Length - MultiLineEnd.Length);
                                        break;
                                    }
                                    else
                                    {
                                        sb.Append(valueStr).Append("\r\n");
                                    }
                                }
                                value = sb.ToString();
                            }
                            else
                            {
                                value = valueStr;
                            }
                            break;

                        case NodeType.Vector:
                            valueStr = reader.ReadLine();
                            int commaIdx = valueStr.IndexOf(',');
                            if (commaIdx == -1
                                || !int.TryParse(valueStr.Substring(0, commaIdx), out int x)
                                || !int.TryParse(valueStr.Substring(commaIdx + 1), out int y))
                            {
                                throw new FormatException($"Failed to parse Vector value {valueStr}.");
                            }
                            value = new Wz_Vector(x, y);
                            break;

                        case NodeType.Property:
                            if (reader.Peek() == '[')
                            {
                                valueStr = reader.ReadLine();
                                if (valueStr == "[no_binary]")
                                {
                                    // ignore flags
                                }
                            }
                            value = null;
                            break;
                    }
                }
                else
                {
                    value = null;
                    reader.SkipLine();
                }
            }

            public enum NodeType
            {
                Property = 0,
                Canvas = 1,
                Sound = 2,
                Uol = 3,
                Vector = 4,
                Convex = 5,
                String = 6,
                Empty = 7,
                I2 = 8,
                I4 = 9,
                R4 = 10,
                R8 = 11,
                I8 = 12,
                UI4 = 13,
                Bool = 14,
                Unknown = 15,
                RawData = 16,
            }

            public static bool TryParseNodeType(string s, out NodeType type)
            {
                switch (s)
                {
                    case "<Property>": type = NodeType.Property; return true;
                    case "<Canvas>": type = NodeType.Canvas; return true;
                    case "<Sound>": type = NodeType.Sound; return true;
                    case "<UOL>": type = NodeType.Uol; return true;
                    case "<Vector>": type = NodeType.Vector; return true;
                    case "<Convex>": type = NodeType.Convex; return true;
                    case "<String>": type = NodeType.String; return true;
                    case "<Empty>": type = NodeType.Empty; return true;
                    case "<I2>": type = NodeType.I2; return true;
                    case "<I4>": type = NodeType.I4; return true;
                    case "<R4>": type = NodeType.R4; return true;
                    case "<R8>": type = NodeType.R8; return true;
                    case "<I8>": type = NodeType.I8; return true;
                    case "<UI4>": type = NodeType.UI4; return true;
                    case "<BOOL>": type = NodeType.Bool; return true;
                    case "<Unknown>": type = NodeType.Unknown; return true;
                    case "<RawData>": type = NodeType.RawData; return true;
                    default: type = NodeType.Unknown; return false;
                }
            }
        }

        internal class Wz_ImageNode : Wz_Node
        {
            public Wz_ImageNode(string nodeText, Wz_Image image) : base(nodeText)
            {
                this.Image = image;
            }

            public Wz_Image Image { get; private set; }
        }
    }
}
