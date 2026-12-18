using System;
using System.Collections.Generic;
using System.Text;
using System.IO;
using System.Linq;
using WzComparerR2.WzLib.Compatibility;

namespace WzComparerR2.WzLib
{
    public class Wz_Structure
    {
        public Wz_Structure()
        {
            this.wz_files = new List<Wz_File>();
            this.ms_files = new List<IMapleStoryFile>();
            this.encryption = new Wz_Crypto();
            this.img_number = 0;
            this.has_basewz = false;
            this.TextEncoding = Wz_Structure.DefaultEncoding;
            this.AutoDetectExtFiles = Wz_Structure.DefaultAutoDetectExtFiles;
            this.ImgCheckDisabled = Wz_Structure.DefaultImgCheckDisabled;
        }

        public List<Wz_File> wz_files;
        public List<IMapleStoryFile> ms_files;
        private readonly List<Wz_File> minorPatchFiles = new List<Wz_File>();
        private readonly List<string> minorPatchNames = new List<string>();
        public Wz_Crypto encryption;
        public Wz_Node WzNode;
        public int img_number;
        public bool has_basewz;

        /// <summary>File names of the applied minor patches, in the order applied.</summary>
        public IReadOnlyList<string> MinorPatchNames => this.minorPatchNames;

        public Encoding TextEncoding { get; set; }
        public bool AutoDetectExtFiles { get; set; }
        public bool ImgCheckDisabled { get; set; }

        // Known profile cache: populated after successful detection, used as fast path for subsequent files.
        // TODO: allow external management of the cache.
        internal WzProfileDetectionCache ProfileCache { get; } = new();

        public void Clear()
        {
            foreach (Wz_File f in this.wz_files)
            {
                f.Close();
            }
            this.wz_files.Clear();
            foreach (IMapleStoryFile f in this.ms_files)
            {
                f.Dispose();
            }
            this.ms_files.Clear();
            foreach (Wz_File f in this.minorPatchFiles)
            {
                f.Close();
            }
            this.minorPatchFiles.Clear();
            this.minorPatchNames.Clear();
            this.encryption.Reset();
            this.img_number = 0;
            this.has_basewz = false;
            this.WzNode = null;
        }

        public void calculate_img_count()
        {
            foreach (Wz_File f in this.wz_files)
            {
                this.img_number += f.ImageCount;
            }
        }

        public void Load(string fileName, bool useBaseWz = false)
        {
            //现在我们已经不需要list了
            this.WzNode = new Wz_Node(Path.GetFileName(fileName));
            if (Path.GetFileName(fileName).ToLower() == "list.wz")
            {
                this.encryption.LoadListWz(Path.GetDirectoryName(fileName));
                foreach (string list in this.encryption.List)
                {
                    WzNode.Nodes.Add(list);
                }
            }
            else
            {
                LoadFile(fileName, WzNode, useBaseWz);
            }
            calculate_img_count();
        }

        public Wz_File LoadFile(string fileName, Wz_Node node, bool useBaseWz = false, bool loadWzAsFolder = false)
        {
            Wz_File file = null;

            try
            {
                file = new Wz_File(fileName, this);
                if (!file.Loaded)
                {
                    throw new Exception("The file is not a valid wz file.");
                }
                this.wz_files.Add(file);
                file.TextEncoding = this.TextEncoding;

                // 1. pre-read and detect version/read rule
                WzPreReadResult preReadResult = null;
                IWzFormatProfile matchedProfile = null;
                foreach (var preReader in WzPreReaders.All)
                {
                    if (preReader.TryPreRead(file, out var result))
                    {
                        matchedProfile = this.TryDetectWzProfile(file, result);
                        if (matchedProfile != null)
                        {
                            preReadResult = result;
                            break;
                        }
                    }
                }

                // Cache on success
                if (matchedProfile != null)
                {
                    this.ProfileCache.Upsert(matchedProfile.CreateCacheEntry(file));
                }

                // 2. detect string encryption, assign to crypto
                if (preReadResult != null && matchedProfile != null)
                {
                    if (!this.encryption.IsDirEncDetected(file))
                    {
                        this.DetectCryptoKeyType(file, matchedProfile, preReadResult);
                    }

                    matchedProfile.AssignDirStringReader(file, this.encryption);
                }

                // 3. full dir tree read
                node.Value = file;
                file.Node = node;
                file.FileStream.Position = file.Header.DirStartPosition;
                file.GetDirTree(node, useBaseWz, loadWzAsFolder);
                file.DetectWzType();
                return file;
            }
            catch
            {
                if (file != null)
                {
                    file.Close();
                    this.wz_files.Remove(file);
                }
                throw;
            }
        }

        private IWzFormatProfile TryDetectWzProfile(Wz_File file, WzPreReadResult preReadResult)
        {
            // Try cached profiles first.
            foreach (var profile in WzFormatProfiles.GetCandidates(preReadResult.Format))
            {
                foreach (var cached in this.ProfileCache.GetCandidates(profile.Name))
                {
                    if (profile.TryDetectCached(file, preReadResult, cached))
                    {
                        this.ProfileCache.MarkHit(cached);
                        return profile;
                    }
                }
            }

            // Full detection: iterate candidate profiles.
            foreach (var profile in WzFormatProfiles.GetCandidates(preReadResult.Format))
            {
                if (profile.TryDetect(file, preReadResult))
                {
                    return profile;
                }
            }

            return null;
        }

        public void LoadImg(string fileName)
        {
            this.WzNode = new Wz_Node(Path.GetFileName(fileName));
            this.LoadImg(fileName, WzNode);
        }

        public void LoadImg(string fileName, Wz_Node node)
        {
            Wz_File file = null;

            try
            {
                file = new Wz_File(fileName, this);
                file.TextEncoding = this.TextEncoding;
                file.Node = node;
                var imgNode = new Wz_Node(node.Text);
                //跳过checksum检测
                var img = new Wz_Image(node.Text, (int)file.FileStream.Length, 0, 0, 0, file)
                {
                    OwnerNode = imgNode,
                    Offset = 0,
                    IsChecksumChecked = true
                };
                imgNode.Value = img;

                node.Nodes.Add(imgNode);
                node.Value = file;
                this.wz_files.Add(file);
            }
            catch
            {
                file?.Close();
                throw;
            }
        }

        /// <summary>
        /// Loads Data.wz (a minor patch in IMG format exported from WZ) and applies it over the opened WZ files.
        /// Node names directly under the root of Data.wz are full paths such as "String\Eqp.img\Eqp\Weapon\1703962\desc":
        /// the first element is the Wz_Type, followed by the directories up to the img, then the property path inside the img.
        /// Entries whose name starts with '-' remove the node at that path.
        /// The patch is applied when the target img is extracted, so it persists after the img is re-extracted.
        /// </summary>
        /// <exception cref="InvalidDataException">The file cannot be read as an IMG.</exception>
        public MinorPatchResult AppendMinorPatch(string fileName)
        {
            Wz_File file = null;
            try
            {
                file = new Wz_File(fileName, this);
                file.TextEncoding = this.TextEncoding;
                var node = new Wz_Node(Path.GetFileName(fileName)) { Value = file };
                file.Node = node;
                var imgNode = new Wz_Node(node.Text);
                var img = new Wz_Image(node.Text, (int)file.FileStream.Length, 0, 0, 0, file)
                {
                    OwnerNode = imgNode,
                    Offset = 0,
                    IsChecksumChecked = true
                };
                imgNode.Value = img;
                node.Nodes.Add(imgNode);

                if (!img.TryExtract(out var ex) || img.Node.Nodes.Count == 0)
                {
                    throw new InvalidDataException("The file cannot be read as an IMG, or it is empty.", ex);
                }

                var result = new MinorPatchResult();
                foreach (Wz_Node entry in img.Node.Nodes)
                {
                    // An entry starting with '-' represents removal of the node at that path.
                    string entryPath = entry.Text ?? string.Empty;
                    bool remove = entryPath.StartsWith("-", StringComparison.Ordinal);
                    string[] path = (remove ? entryPath.Substring(1) : entryPath).Split('\\');
                    if (!this.TryFindMinorPatchTarget(path, !remove, file, result.CreatedNodes, out Wz_Image targetImg, out int propStart))
                    {
                        result.Skipped.Add(entry.Text);
                        continue;
                    }
                    targetImg.AddMinorPatch(path.Skip(propStart).ToArray(), entry, remove);
                    result.AppliedCount++;
                    if (Enum.TryParse(path[0], true, out Wz_Type patchedType))
                    {
                        result.AffectedTypes.Add(patchedType);
                    }
                    if (remove)
                    {
                        result.RemovedCount++;
                    }
                }

                if (result.AppliedCount > 0)
                {
                    this.minorPatchFiles.Add(file);
                    this.minorPatchNames.Add(Path.GetFileName(fileName));
                    // Keep it open because canvases etc. in the patch reference it
                }
                else
                {
                    file.Close();
                }
                return result;
            }
            catch
            {
                file?.Close();
                throw;
            }
        }

        private bool TryFindMinorPatchTarget(string[] path, bool createMissing, Wz_File patchFile, List<Wz_Node> createdTops, out Wz_Image img, out int propertyStart)
        {
            img = null;
            propertyStart = 0;
            if (path.Length < 3 || !Enum.TryParse(path[0], true, out Wz_Type type) || type == Wz_Type.Unknown)
            {
                return false;
            }

            var roots = new List<Wz_Node>();
            Wz_File baseWz = null;
            foreach (Wz_File wzf in this.wz_files)
            {
                if (wzf.Type == type && !wzf.IsSubDir && wzf.Node != null && wzf.Node.Nodes.Count > 0)
                {
                    roots.Add(wzf.Node);
                }
                else if (wzf.Type == Wz_Type.Base && !wzf.IsSubDir)
                {
                    baseWz = wzf;
                }
            }
            if (roots.Count == 0 && baseWz != null)
            {
                // New layout (each WZ directory is placed under Base.wz)
                Wz_Node dir = baseWz.Node.Nodes[type.ToString()];
                if (dir != null && dir.Nodes.Count > 0)
                {
                    roots.Add(dir);
                }
            }

            foreach (Wz_Node root in roots)
            {
                Wz_Node cursor = root;
                for (int i = 1; i < path.Length - 1 && cursor != null; i++)
                {
                    cursor = cursor.Nodes[path[i]];
                    var candidate = cursor?.GetValue<Wz_Image>();
                    if (candidate != null)
                    {
                        img = candidate;
                        propertyStart = i + 1;
                        return true;
                    }
                }
            }

            // The target img does not exist in the client: create the img (and any intermediate directories) as a newly added patch.
            if (createMissing && roots.Count > 0)
            {
                int imgIndex = -1;
                for (int i = 1; i < path.Length - 1; i++)
                {
                    if (path[i].EndsWith(".img", StringComparison.OrdinalIgnoreCase))
                    {
                        imgIndex = i;
                        break;
                    }
                }
                if (imgIndex < 0)
                {
                    return false;
                }

                Wz_Node cursor = roots[0];
                Wz_Node createdTop = null;
                for (int i = 1; i <= imgIndex; i++)
                {
                    Wz_Node next = cursor.Nodes[path[i]];
                    if (next == null)
                    {
                        next = cursor.Nodes.Add(path[i]);
                        createdTop ??= next;
                        if (i == imgIndex)
                        {
                            var newImg = new Wz_Image(path[i], 0, 0, 0, 0, patchFile) { OwnerNode = next };
                            newImg.MarkAsPatchOnly();
                            next.Value = newImg;
                        }
                    }
                    cursor = next;
                }
                if (createdTop != null)
                {
                    createdTops.Add(createdTop);
                }
                img = cursor.GetValue<Wz_Image>();
                propertyStart = imgIndex + 1;
                return img != null;
            }
            return false;
        }

        public void LoadKMST1125DataWz(string fileName)
        {
            this.LoadWzFolder(Path.GetDirectoryName(fileName), ref this.WzNode, true);
            calculate_img_count();
        }

        public bool IsKMST1125WzFormat(string fileName)
        {
            if (!string.Equals(Path.GetExtension(fileName), ".wz", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string iniFile = Path.ChangeExtension(fileName, ".ini");
            if (!File.Exists(iniFile))
            {
                return false;
            }

            // check if the file is an empty wzfile via pre-read
            using (var file = new Wz_File(fileName, this))
            {
                if (!file.Loaded)
                {
                    return false;
                }
                foreach (var preReader in WzPreReaders.All)
                {
                    if (preReader.TryPreRead(file, out var result))
                    {
                        return !result.Nodes.Any(n => n.NodeType == 0x02 || n.NodeType == 0x04);
                    }
                }
                return false;
            }
        }

        public void LoadWzFolder(string folder, ref Wz_Node node, bool useBaseWz = false)
        {
            string baseName = Path.Combine(folder, Path.GetFileName(folder));
            string entryWzFileName = Path.ChangeExtension(baseName, ".wz");
            string iniFileName = Path.ChangeExtension(baseName, ".ini");
            Func<int, string> extraWzFileName = _index => Path.ChangeExtension($"{baseName}_{_index:D3}", ".wz");

            // load iniFile
            int? lastWzIndex = null;
            if (File.Exists(iniFileName))
            {
                var iniConf = File.ReadAllLines(iniFileName).Select(row =>
                {
                    string[] columns = row.Split('|');
                    string key = columns.Length > 0 ? columns[0] : null;
                    string value = columns.Length > 1 ? columns[1] : null;
                    return new KeyValuePair<string, string>(key, value);
                });
                if (int.TryParse(iniConf.FirstOrDefault(kv => kv.Key == "LastWzIndex").Value, out var indexFromIni))
                {
                    lastWzIndex = indexFromIni;
                }
            }

            // ini file missing or unexpected format
            if (lastWzIndex == null)
            {
                for (int i = 0; ; i++)
                {
                    string extraFile = extraWzFileName(i);
                    if (!File.Exists(extraFile))
                    {
                        break;
                    }
                    lastWzIndex = i;
                }
            }

            // load entry file
            if (node == null)
            {
                node = new Wz_Node(Path.GetFileName(entryWzFileName));
            }
            var entryWzf = this.LoadFile(entryWzFileName, node, useBaseWz, true);

            // load extra file
            if (lastWzIndex != null)
            {
                for (int i = 0, j = lastWzIndex.Value; i <= j; i++)
                {
                    string extraFile = extraWzFileName(i);
                    var tempNode = new Wz_Node(Path.GetFileName(extraFile));
                    var extraWzf = this.LoadFile(extraFile, tempNode, false, true);

                    /*
                     * there is a little hack here, we'll move all img to the entry file, and each img still refers to the original wzfile.
                     * before:
                     *   base.wz (Wz_File)
                     *   |- a.img (Wz_Image)
                     *   base_000.wz (Wz_File)
                     *   |- b.img (Wz_Image) { wz_f = base_000.wz }
                     *   
                     * after:
                     *   base.wz (Wz_File) { mergedFiles = [base_000.wz] }
                     *   |- a.img (Wz_Image)  { wz_f = base.wz }
                     *   |- b.img (Wz_Image)  { wz_f = base_000.wz }
                     *   
                     * this.wz_files references all opened files so they can be closed correctly.
                     */

                    entryWzf.MergeWzFile(extraWzf);
                }
            }
        }

        public void LoadMsFile(string fileName)
        {
            this.LoadMsFile(fileName, ref this.WzNode);
        }

        private void LoadMsFile(string fileName, ref Wz_Node node)
        {
            List<Exception> exceptions = new(2);
            if (node == null)
            {
                node = new Wz_Node(Path.GetFileName(fileName));
            }

            bool loaded = false;
            // try ms file v1
            if (!loaded)
            {
                Ms_File file = null;
                try
                {
                    file = new Ms_File(fileName, this);
                    file.ReadEntries();
                    file.GetDirTree(node);
                    this.ms_files.Add(file);
                    loaded = true;
                }
                catch(Exception ex)
                {
                    if (file != null)
                    {
                        file.Close();
                        this.ms_files.Remove(file);
                    }
                    exceptions.Add(ex);
                }
            }

            // try ms file v2
            if (!loaded)
            {
                Ms_FileV2 file = null;
                try
                {
                    file = new Ms_FileV2(fileName, this);
                    file.ReadEntries();
                    file.GetDirTree(node);
                    this.ms_files.Add(file);
                    loaded = true;
                }
                catch (Exception ex)
                {
                    if (file != null)
                    {
                        file.Close();
                        this.ms_files.Remove(file);
                    }
                    exceptions.Add(ex);
                }
            }
            
            // return errors
            if (!loaded)
            {
                throw new AggregateException("Failed to load ms files.", exceptions.ToArray());
            }
        }

        private void DetectCryptoKeyType(Wz_File file, IWzFormatProfile profile, WzPreReadResult preReadResult)
        {
            profile.DetectCryptoKeyType(file, this.encryption, preReadResult, out var pkg1KeyType, out var pkg2KeyType);
            if (pkg1KeyType != Wz_CryptoKeyType.Unknown)
                this.encryption.Pkg1EncType = pkg1KeyType;
            if (pkg2KeyType != Wz_CryptoKeyType.Unknown)
                this.encryption.Pkg2EncType = pkg2KeyType;
        }

        public class MinorPatchResult
        {
            /// <summary>Number of entries whose target img was found and registered.</summary>
            public int AppliedCount { get; internal set; }

            /// <summary>Number of AppliedCount entries that remove nodes.</summary>
            public int RemovedCount { get; internal set; }

            /// <summary>Wz_Types the patch was applied to.</summary>
            /// <summary>Top-level img/directory nodes newly created by the patch.</summary>
            public List<Wz_Node> CreatedNodes { get; } = new List<Wz_Node>();

            public HashSet<Wz_Type> AffectedTypes { get; } = new HashSet<Wz_Type>();

            /// <summary>Paths of entries whose target was not found.</summary>
            public List<string> Skipped { get; } = new List<string>();
        }

        #region Global Settings
        public static Encoding DefaultEncoding
        {
            get { return _defaultEncoding ?? Encoding.Default; }
            set { _defaultEncoding = value; }
        }

        private static Encoding _defaultEncoding;

        public static bool DefaultAutoDetectExtFiles { get; set; }

        public static bool DefaultImgCheckDisabled { get; set; }

        #endregion
    }
}
