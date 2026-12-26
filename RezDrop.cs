using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace RezDrop
{
    internal sealed class ResourceEntry
    {
        public string RelativePath;
        public long Position;
        public long Size;
    }

    internal sealed class ExtractResult
    {
        public string OutputDirectory;
        public int DirectoryCount;
        public int ResourceCount;
        public int ErrorCount;
    }

    internal static class RezArchiveExtractor
    {
        public static ExtractResult Extract(string rezPath, Action<string> log, Action<int> progress)
        {
            if (rezPath == null) throw new ArgumentNullException("rezPath");
            string fullPath = Path.GetFullPath(rezPath);
            if (!File.Exists(fullPath)) throw new FileNotFoundException("REZ 파일을 찾을 수 없습니다.", fullPath);

            string parent = Path.GetDirectoryName(fullPath);
            string baseName = Path.GetFileNameWithoutExtension(fullPath);
            string outputDir = GetUniqueDirectory(Path.Combine(parent, baseName));

            if (log != null) log("대상 폴더: " + outputDir);

            var resources = new List<ResourceEntry>();
            int dirCount = 0;

            using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536))
            {
                if (fs.Length < 59)
                    throw new InvalidDataException("파일이 너무 작아 REZ 형식이 아닙니다.");

                byte[] header = ReadExact(fs, 0, 59);
                if (header[0] != 0x3F || header[1] != 0x0A || header[20] != 0x37 || header[21] != 0x4A)
                    throw new InvalidDataException("서든어택 전용 REZ 헤더가 아닙니다.");

                long rootPos = ReadUInt32(header, 26);
                long rootSize = ReadUInt32(header, 30);
                if (rootSize <= 0 || rootPos + rootSize > fs.Length)
                    throw new InvalidDataException("루트 디렉터리 범위가 파일 크기를 벗어났습니다.");

                var visited = new HashSet<string>();
                Directory.CreateDirectory(outputDir);
                ParseDirectory(fs, rootPos, rootSize, new List<string>(), resources, ref dirCount, visited);

                if (log != null) log(string.Format(CultureInfo.InvariantCulture, "항목 분석 완료: 디렉터리 {0}개, 리소스 {1}개", dirCount, resources.Count));

                int total = resources.Count;
                int errors = 0;
                long totalBytes = 0;
                string outputRoot = Path.GetFullPath(outputDir);
                if (!outputRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                    outputRoot += Path.DirectorySeparatorChar;

                var buffer = new byte[65536];
                for (int i = 0; i < total; i++)
                {
                    ResourceEntry res = resources[i];
                    try
                    {
                        string relative = SanitizeRelativePath(res.RelativePath);
                        string destination = Path.GetFullPath(Path.Combine(outputDir, relative));
                        if (!destination.StartsWith(outputRoot, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("출력 폴더 밖의 경로입니다.");

                        if (res.Position < 0 || res.Size < 0 || res.Position + res.Size > fs.Length)
                            throw new InvalidDataException("리소스 데이터 범위가 파일 크기를 벗어났습니다.");

                        string dir = Path.GetDirectoryName(destination);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                        fs.Position = res.Position;
                        long remaining = res.Size;
                        using (var outFs = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                        {
                            while (remaining > 0)
                            {
                                int toRead = (int)Math.Min((long)buffer.Length, remaining);
                                int read = fs.Read(buffer, 0, toRead);
                                if (read <= 0) throw new EndOfStreamException("리소스 데이터가 예상보다 짧습니다.");
                                outFs.Write(buffer, 0, read);
                                remaining -= read;
                            }
                        }

                        totalBytes += res.Size;
                    }
                    catch (Exception ex)
                    {
                        errors++;
                        if (log != null) log("실패: " + res.RelativePath + " - " + ex.Message);
                    }

                    if (progress != null)
                    {
                        int pct = total == 0 ? 100 : (int)(((long)(i + 1) * 100L) / total);
                        progress(pct);
                    }
                }

                if (log != null)
                {
                    log(string.Format(CultureInfo.InvariantCulture, "추출 완료: 리소스 {0}개, {1:N0}바이트, 실패 {2}개", total, totalBytes, errors));
                }

                return new ExtractResult
                {
                    OutputDirectory = outputDir,
                    DirectoryCount = dirCount,
                    ResourceCount = total,
                    ErrorCount = errors
                };
            }
        }

        private static void ParseDirectory(FileStream fs, long pos, long size, List<string> parts,
            List<ResourceEntry> resources, ref int dirCount, HashSet<string> visited)
        {
            if (pos < 0 || size < 0 || pos + size > fs.Length)
                throw new InvalidDataException("디렉터리 블록 범위가 잘못되었습니다.");

            string visitKey = pos.ToString(CultureInfo.InvariantCulture) + ":" + size.ToString(CultureInfo.InvariantCulture);
            if (!visited.Add(visitKey)) return;

            byte[] block = ReadExact(fs, pos, (int)size);
            int i = 0;
            while (i < block.Length)
            {
                if (block.Length - i < 16)
                    throw new InvalidDataException("디렉터리 엔트리가 잘렸습니다.");

                uint type = ReadUInt32(block, i);
                long entryPos = ReadUInt32(block, i + 4);
                long entrySize = ReadUInt32(block, i + 8);
                i += 16;

                if (type == 1)
                {
                    string dirName = ReadCString(block, ref i, block.Length);
                    dirCount++;
                    var childParts = new List<string>(parts);
                    childParts.Add(dirName);
                    ParseDirectory(fs, entryPos, entrySize, childParts, resources, ref dirCount, visited);
                }
                else if (type == 0)
                {
                    if (block.Length - i < 12)
                        throw new InvalidDataException("리소스 헤더가 잘렸습니다.");

                    byte[] extBytes = new byte[4];
                    Buffer.BlockCopy(block, i + 4, extBytes, 0, 4);
                    uint keyCount = ReadUInt32(block, i + 8);
                    i += 12;

                    string name = ReadCString(block, ref i, block.Length);
                    ReadCString(block, ref i, block.Length); // description
                    long keyBytes = (long)keyCount * 4L;
                    if (keyBytes < 0 || keyBytes > block.Length - i)
                        throw new InvalidDataException("리소스 키 배열이 범위를 벗어났습니다.");
                    i += (int)keyBytes;

                    string ext = ReverseExtension(extBytes);
                    var relParts = new List<string>(parts);
                    string leaf = name;
                    if (ext.Length > 0) leaf += "." + ext;
                    relParts.Add(leaf);

                    var entry = new ResourceEntry();
                    entry.RelativePath = string.Join("\\", relParts.ToArray());
                    entry.Position = entryPos;
                    entry.Size = entrySize;
                    resources.Add(entry);
                }
                else
                {
                    throw new InvalidDataException("알 수 없는 디렉터리 엔트리 타입: " + type.ToString(CultureInfo.InvariantCulture));
                }
            }
        }

        private static string ReadCString(byte[] block, ref int index, int end)
        {
            int start = index;
            while (index < end && block[index] != 0) index++;
            if (index >= end) throw new InvalidDataException("NUL로 끝나지 않는 문자열이 있습니다.");
            string value = Encoding.GetEncoding(1252).GetString(block, start, index - start);
            index++;
            return value;
        }

        private static string ReverseExtension(byte[] raw)
        {
            int len = 0;
            while (len < 4 && raw[len] != 0) len++;
            var sb = new StringBuilder(len);
            for (int i = len - 1; i >= 0; i--)
            {
                char c = (char)raw[i];
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-')
                    sb.Append(c);
            }
            return sb.ToString();
        }

        private static string SanitizeRelativePath(string relative)
        {
            string[] rawParts = relative.Split(new char[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            var safe = new List<string>();
            char[] invalid = Path.GetInvalidFileNameChars();
            foreach (string raw in rawParts)
            {
                string part = raw;
                if (part == "." || part == "..") throw new InvalidDataException("안전하지 않은 경로 성분이 있습니다.");
                foreach (char c in invalid) part = part.Replace(c, '_');
                part = part.Trim().TrimEnd('.');
                if (part.Length == 0) part = "_";
                string stem = part.Split('.')[0].ToUpperInvariant();
                if (IsReservedName(stem)) part = "_" + part;
                safe.Add(part);
            }
            if (safe.Count == 0) throw new InvalidDataException("빈 리소스 경로입니다.");
            return Path.Combine(safe.ToArray());
        }

        private static bool IsReservedName(string stem)
        {
            if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL") return true;
            if (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && stem[3] >= '1' && stem[3] <= '9') return true;
            return false;
        }

        private static string GetUniqueDirectory(string preferred)
        {
            if (!Directory.Exists(preferred) && !File.Exists(preferred)) return preferred;
            for (int n = 2; n < 10000; n++)
            {
                string candidate = preferred + " (" + n.ToString(CultureInfo.InvariantCulture) + ")";
                if (!Directory.Exists(candidate) && !File.Exists(candidate)) return candidate;
            }
            throw new IOException("사용 가능한 출력 폴더 이름을 찾지 못했습니다: " + preferred);
        }

        private static byte[] ReadExact(FileStream fs, long offset, int count)
        {
            var data = new byte[count];
            fs.Position = offset;
            int readTotal = 0;
            while (readTotal < count)
            {
                int read = fs.Read(data, readTotal, count - readTotal);
                if (read <= 0) throw new EndOfStreamException("파일을 읽는 중 예상치 못하게 끝났습니다.");
                readTotal += read;
            }
            return data;
        }

        private static uint ReadUInt32(byte[] data, int offset)
        {
            return (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));
        }
    }

    internal sealed class MainForm : Form
    {
        private readonly List<string> initialArgs = new List<string>();
        private Label hintLabel;
        private TextBox logBox;
        private Label statusLabel;
        private ProgressBar progressBar;
        private bool busy;

        public MainForm(string[] args)
        {
            if (args != null) initialArgs.AddRange(args);

            Text = "REZ 드래그 추출기";
            Width = 720;
            Height = 460;
            MinimumSize = new Size(520, 320);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Malgun Gothic", 9F);
            AllowDrop = true;

            hintLabel = new Label();
            hintLabel.Text = "REZ 파일을 이 창으로 끌어다 놓으세요.\r\n파일이 있는 폴더에 같은 이름의 새 폴더를 만들고 내용물을 추출합니다.";
            hintLabel.TextAlign = ContentAlignment.MiddleCenter;
            hintLabel.BackColor = Color.FromArgb(235, 244, 255);
            hintLabel.Dock = DockStyle.Top;
            hintLabel.Height = 64;
            hintLabel.AllowDrop = true;
            Controls.Add(hintLabel);

            logBox = new TextBox();
            logBox.Multiline = true;
            logBox.ReadOnly = true;
            logBox.ScrollBars = ScrollBars.Vertical;
            logBox.Dock = DockStyle.Fill;
            logBox.Font = new Font("Consolas", 9F);
            logBox.BackColor = Color.White;
            logBox.AllowDrop = true;
            Controls.Add(logBox);
            logBox.BringToFront();

            progressBar = new ProgressBar();
            progressBar.Dock = DockStyle.Bottom;
            progressBar.Height = 20;
            progressBar.Minimum = 0;
            progressBar.Maximum = 100;
            progressBar.AllowDrop = true;
            Controls.Add(progressBar);

            statusLabel = new Label();
            statusLabel.Text = "대기 중 - REZ 파일을 끌어다 놓으세요.";
            statusLabel.TextAlign = ContentAlignment.MiddleLeft;
            statusLabel.Dock = DockStyle.Bottom;
            statusLabel.Height = 28;
            statusLabel.AllowDrop = true;
            Controls.Add(statusLabel);

            EnableDrop(this);
            EnableDrop(hintLabel);
            EnableDrop(logBox);
            EnableDrop(progressBar);
            EnableDrop(statusLabel);

            Shown += delegate
            {
                if (initialArgs.Count > 0)
                {
                    var files = FilterRezFiles(initialArgs.ToArray());
                    if (files.Count > 0) StartProcessing(files);
                }
            };
        }

        private void EnableDrop(Control control)
        {
            control.AllowDrop = true;
            control.DragEnter += OnDragEnter;
            control.DragDrop += OnDragDrop;
        }

        private void OnDragEnter(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
                e.Effect = files != null && files.Length > 0 ? DragDropEffects.Copy : DragDropEffects.None;
            }
            else
            {
                e.Effect = DragDropEffects.None;
            }
        }

        private void OnDragDrop(object sender, DragEventArgs e)
        {
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0) return;
            ProcessDropped(files);
        }

        private void ProcessDropped(string[] files)
        {
            if (busy)
            {
                AppendLog("이미 추출 작업이 진행 중입니다. 끝난 뒤 다시 시도하세요.");
                return;
            }

            var valid = FilterRezFiles(files);
            if (valid.Count == 0)
            {
                AppendLog("처리할 .rez 파일이 없습니다. REZ 파일만 끌어다 놓으세요.");
                statusLabel.Text = "대기 중";
                return;
            }
            if (valid.Count != files.Length)
            {
                AppendLog("REZ가 아닌 항목은 건너뜁니다.");
            }
            StartProcessing(valid);
        }

        private List<string> FilterRezFiles(string[] files)
        {
            var valid = new List<string>();
            foreach (string f in files)
            {
                if (File.Exists(f) && string.Equals(Path.GetExtension(f), ".rez", StringComparison.OrdinalIgnoreCase))
                    valid.Add(f);
            }
            return valid;
        }

        private void StartProcessing(List<string> files)
        {
            busy = true;
            progressBar.Value = 0;
            logBox.Clear();
            statusLabel.Text = "작업 시작...";
            Thread thread = new Thread(delegate() { ProcessFiles(files); });
            thread.IsBackground = true;
            thread.Start();
        }

        private void ProcessFiles(List<string> files)
        {
            int succeeded = 0;
            int failedFiles = 0;
            for (int i = 0; i < files.Count; i++)
            {
                string path = files[i];
                int index = i + 1;
                UI(delegate
                {
                    statusLabel.Text = string.Format(CultureInfo.InvariantCulture, "[{0}/{1}] {2}", index, files.Count, path);
                    progressBar.Value = 0;
                    AppendLog(string.Format(CultureInfo.InvariantCulture, "===== [{0}/{1}] {2} =====", index, files.Count, path));
                });

                try
                {
                    ExtractResult result = RezArchiveExtractor.Extract(
                        path,
                        delegate(string msg) { UI(delegate { AppendLog(msg); }); },
                        delegate(int pct) { UI(delegate { progressBar.Value = Math.Max(0, Math.Min(100, pct)); }); });

                    UI(delegate
                    {
                        progressBar.Value = 100;
                        AppendLog(string.Format(CultureInfo.InvariantCulture,
                            "저장 위치: {0}\r\n디렉터리 {1}개, 리소스 {2}개, 실패 {3}개",
                            result.OutputDirectory, result.DirectoryCount, result.ResourceCount, result.ErrorCount));
                    });
                    if (result.ErrorCount == 0) succeeded++;
                    else failedFiles++;
                }
                catch (Exception ex)
                {
                    failedFiles++;
                    UI(delegate { AppendLog("오류: " + ex.Message); });
                }
                UI(delegate { AppendLog(""); });
            }

            UI(delegate
            {
                busy = false;
                progressBar.Value = 100;
                if (failedFiles == 0)
                    statusLabel.Text = string.Format(CultureInfo.InvariantCulture, "완료: {0}개 파일 추출 성공", succeeded);
                else
                    statusLabel.Text = string.Format(CultureInfo.InvariantCulture, "완료: 성공 {0}개, 실패 {1}개", succeeded, failedFiles);
            });
        }

        private void UI(Action action)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { Invoke(action); } catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
            }
            else
            {
                action();
            }
        }

        private void AppendLog(string message)
        {
            if (logBox.TextLength > 0) logBox.AppendText("\r\n");
            logBox.AppendText(message);
            logBox.SelectionStart = logBox.TextLength;
            logBox.ScrollToCaret();
        }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args != null && args.Length >= 1 && string.Equals(args[0], "--cli", StringComparison.OrdinalIgnoreCase))
            {
                int failures = 0;
                for (int i = 1; i < args.Length; i++)
                {
                    try
                    {
                        ExtractResult result = RezArchiveExtractor.Extract(args[i], delegate(string msg) { Console.WriteLine(msg); }, null);
                        Console.WriteLine("저장 위치: " + result.OutputDirectory);
                        if (result.ErrorCount > 0) failures++;
                    }
                    catch (Exception ex)
                    {
                        failures++;
                        Console.Error.WriteLine("오류: " + ex.Message);
                    }
                }
                return failures == 0 ? 0 : 1;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm(args));
            return 0;
        }
    }
}
