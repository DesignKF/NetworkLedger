using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace NetworkLedger.Bootstrap
{
    internal static class SetupBootstrapper
    {
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("NLSTP360");

        [STAThread]
        private static int Main(string[] args)
        {
            bool silent = HasArg(args, "--silent");
            string extractDir = Path.Combine(Path.GetTempPath(), "NetworkLedgerSetup-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Form splash = null;
            try
            {
                if (!silent)
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    splash = CreateSplash();
                    splash.Show();
                    Application.DoEvents();
                }

                string selfPath = Process.GetCurrentProcess().MainModule.FileName;
                ExtractEmbeddedPayload(selfPath, extractDir);

                if (splash != null)
                {
                    splash.Close();
                    splash.Dispose();
                    splash = null;
                }

                string setupExe = Path.Combine(extractDir, "NetworkLedger.exe");
                if (!File.Exists(setupExe))
                {
                    if (!silent)
                        MessageBox.Show("Installer payload is missing NetworkLedger.exe.", "Network Ledger Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }

                var psi = new ProcessStartInfo(setupExe);
                psi.UseShellExecute = false;
                psi.WorkingDirectory = extractDir;
                var forwarded = new List<string>();
                forwarded.Add("--setup");
                forwarded.Add("--source");
                forwarded.Add(QuoteArg(extractDir));
                for (int i = 0; i < args.Length; i++)
                {
                    forwarded.Add(QuoteArg(args[i]));
                }
                psi.Arguments = string.Join(" ", forwarded.ToArray());

                using (Process proc = Process.Start(psi))
                {
                    if (proc == null) return 1;
                    proc.WaitForExit();
                    return proc.ExitCode;
                }
            }
            catch (Exception ex)
            {
                if (splash != null)
                {
                    try { splash.Close(); splash.Dispose(); } catch { }
                }
                if (!silent)
                    MessageBox.Show("Could not start Network Ledger Setup.\n\n" + ex.Message, "Network Ledger Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
                else
                    Console.Error.WriteLine(ex.Message);
                return 1;
            }
            finally
            {
                for (int i = 0; i < 6; i++)
                {
                    try
                    {
                        if (Directory.Exists(extractDir))
                            Directory.Delete(extractDir, true);
                        break;
                    }
                    catch
                    {
                        Thread.Sleep(250);
                    }
                }
            }
        }

        private static bool HasArg(string[] args, string flag)
        {
            for (int i = 0; i < args.Length; i++)
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        private static string QuoteArg(string arg)
        {
            if (arg.Length == 0) return "\"\"";
            if (arg.IndexOf(' ') < 0 && arg.IndexOf('\t') < 0 && arg.IndexOf('"') < 0) return arg;
            string escaped = arg.Replace("\"", "\\\"");
            int trailing = 0;
            while (trailing < escaped.Length && escaped[escaped.Length - 1 - trailing] == '\\') trailing++;
            if (trailing > 0) escaped += new string('\\', trailing);
            return "\"" + escaped + "\"";
        }

        private static Form CreateSplash()
        {
            var f = new Form();
            f.Text = "Network Ledger Setup";
            f.FormBorderStyle = FormBorderStyle.None;
            f.StartPosition = FormStartPosition.CenterScreen;
            f.Size = new Size(380, 118);
            f.BackColor = Color.FromArgb(32, 33, 36);
            f.ForeColor = Color.FromArgb(243, 245, 249);
            try { f.Icon = Icon.ExtractAssociatedIcon(Process.GetCurrentProcess().MainModule.FileName); } catch { }

            var title = new Label();
            title.Text = "Network Ledger Setup";
            title.Font = new Font("Segoe UI", 12f, FontStyle.Bold);
            title.AutoSize = true;
            title.Location = new Point(22, 22);

            var sub = new Label();
            sub.Text = "Preparing sleek installer environment…";
            sub.Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);
            sub.ForeColor = Color.FromArgb(195, 203, 214);
            sub.AutoSize = true;
            sub.Location = new Point(23, 52);

            var bar = new ProgressBar();
            bar.Style = ProgressBarStyle.Marquee;
            bar.Location = new Point(23, 82);
            bar.Size = new Size(334, 8);

            f.Controls.Add(title);
            f.Controls.Add(sub);
            f.Controls.Add(bar);
            return f;
        }

        private static void ExtractEmbeddedPayload(string exePath, string destinationRoot)
        {
            using (var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                long payloadEnd = ResolvePayloadEnd(fs);
                if (payloadEnd < 16)
                    throw new InvalidDataException("Installer payload trailer is missing.");

                int scanLen = (int)Math.Min(32L, payloadEnd);
                fs.Seek(payloadEnd - scanLen, SeekOrigin.Begin);
                byte[] tail = new byte[scanLen];
                ReadExact(fs, tail, 0, scanLen);

                int magicPos = -1;
                for (int pos = scanLen - 8; pos >= 8; pos--)
                {
                    bool match = true;
                    for (int j = 0; j < 8; j++)
                    {
                        if (tail[pos + j] != Magic[j]) { match = false; break; }
                    }
                    if (match) { magicPos = pos; break; }
                }
                if (magicPos < 8)
                    throw new InvalidDataException("Installer payload signature mismatch.");

                long zipLength = BitConverter.ToInt64(tail, magicPos - 8);
                long zipOffset = (payloadEnd - scanLen + magicPos - 8) - zipLength;
                if (zipLength <= 0 || zipOffset <= 0)
                    throw new InvalidDataException("Invalid installer payload length.");

                fs.Seek(zipOffset, SeekOrigin.Begin);
                Directory.CreateDirectory(destinationRoot);
                using (var slice = new SubReadStream(fs, zipOffset, zipLength))
                using (var archive = new ZipArchive(slice, ZipArchiveMode.Read, false))
                {
                    string prefix = "Network Ledger/";
                    string fullDestRoot = Path.GetFullPath(destinationRoot);
                    if (!fullDestRoot.EndsWith(Path.DirectorySeparatorChar.ToString()))
                        fullDestRoot += Path.DirectorySeparatorChar;

                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        string rel = entry.FullName;
                        if (rel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                            rel = rel.Substring(prefix.Length);
                        if (string.IsNullOrEmpty(rel)) continue;
                        if (rel.EndsWith("/"))
                        {
                            Directory.CreateDirectory(Path.Combine(destinationRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
                            continue;
                        }
                        string dest = Path.GetFullPath(Path.Combine(destinationRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
                        if (!dest.StartsWith(fullDestRoot, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Unsafe entry in installer payload.");
                        Directory.CreateDirectory(Path.GetDirectoryName(dest));
                        entry.ExtractToFile(dest, true);
                    }
                }
            }
        }

        private static long ResolvePayloadEnd(FileStream fs)
        {
            // PE OptionalHeader DataDirectory[4] (SECURITY) points to Authenticode signature appended at EOF when signed.
            byte[] dos = new byte[64];
            fs.Seek(0, SeekOrigin.Begin);
            ReadExact(fs, dos, 0, 64);
            int peOffset = BitConverter.ToInt32(dos, 60);
            if (peOffset > 0 && peOffset + 24 < fs.Length)
            {
                fs.Seek(peOffset + 24, SeekOrigin.Begin);
                byte[] opt = new byte[2];
                ReadExact(fs, opt, 0, 2);
                ushort magic = BitConverter.ToUInt16(opt, 0);
                int certDirOffset = magic == 0x20B ? peOffset + 24 + 112 + (4 * 8) : peOffset + 24 + 96 + (4 * 8);
                if (certDirOffset + 8 <= fs.Length)
                {
                    fs.Seek(certDirOffset, SeekOrigin.Begin);
                    byte[] dirBytes = new byte[8];
                    ReadExact(fs, dirBytes, 0, 8);
                    uint certFileOffset = BitConverter.ToUInt32(dirBytes, 0);
                    uint certSize = BitConverter.ToUInt32(dirBytes, 4);
                    if (certFileOffset > 0 && certSize > 0 && certFileOffset < fs.Length)
                        return certFileOffset;
                }
            }
            return fs.Length;
        }

        private static void ReadExact(Stream s, byte[] buffer, int offset, int count)
        {
            int read = 0;
            while (read < count)
            {
                int n = s.Read(buffer, offset + read, count - read);
                if (n <= 0) throw new EndOfStreamException();
                read += n;
            }
        }

        private sealed class SubReadStream : Stream
        {
            private readonly Stream inner;
            private readonly long start;
            private readonly long length;
            private long position;

            public SubReadStream(Stream inner, long start, long length)
            {
                this.inner = inner;
                this.start = start;
                this.length = length;
            }

            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return true; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { return length; } }
            public override long Position
            {
                get { return position; }
                set { Seek(value, SeekOrigin.Begin); }
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                long rem = length - position;
                if (rem <= 0) return 0;
                if (count > rem) count = (int)rem;
                inner.Seek(start + position, SeekOrigin.Begin);
                int n = inner.Read(buffer, offset, count);
                position += n;
                return n;
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                long target = origin == SeekOrigin.Begin ? offset :
                    origin == SeekOrigin.Current ? position + offset : length + offset;
                if (target < 0) target = 0;
                if (target > length) target = length;
                position = target;
                return position;
            }

            public override void Flush() { }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
        }
    }
}
