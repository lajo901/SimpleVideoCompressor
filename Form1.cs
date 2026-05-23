namespace SimpleVideoCompressor;

public partial class Form1 : Form
{
    private readonly List<Job> _jobs = new();

    private CancellationTokenSource? _encodeCts;
    private CancellationTokenSource? _estimateCts;

    private DataGridView grid = new();
    private ComboBox presetBox = new();
    private TextBox outFolder = new();
    private Button pickOutBtn = new();
    private Button addBtn = new();
    private Button removeBtn = new();
    private Button startBtn = new();
    private Button stopBtn = new();
    private ProgressBar progress = new();
    private Label status = new();

    public Form1()
    {
        InitializeComponent();
        BuildUI();
        LoadSettings();
        FormClosing += (_, __) => SaveSettings();
    }

    private void BuildUI()
    {
        Text = "Simple Video Compressor";
        Width = 1000;
        Height = 600;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3
        };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 60));
        Controls.Add(root);

        var top = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(8),
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoScroll = true
        };

        presetBox.Width = 280;
        presetBox.DropDownStyle = ComboBoxStyle.DropDownList;
        presetBox.Items.AddRange(new object[]
        {
            "Fast (H.264 x264) CRF23",
            "Smaller (H.265 x265) CRF28",
            "Exact 50% size (H.265 bitrate)"
        });
        presetBox.SelectedIndexChanged += (_, __) =>
        {
            UserSettings.Default.SelectedPreset = presetBox.SelectedIndex;
            UserSettings.Default.Save();
            RestartLightEstimationForAllQueued();
        };

        outFolder.Width = 420;

        pickOutBtn.Text = "Output…";
        pickOutBtn.Click += (_, __) =>
        {
            using var dlg = new FolderBrowserDialog();
            dlg.SelectedPath = outFolder.Text;
            if (dlg.ShowDialog() == DialogResult.OK)
            {
                outFolder.Text = dlg.SelectedPath;
                UserSettings.Default.OutputFolder = outFolder.Text;
                UserSettings.Default.Save();
            }
        };

        addBtn.Text = "Add files…";
        addBtn.Click += AddFiles;

        removeBtn.Text = "Remove";
        removeBtn.Click += (_, __) => RemoveSelected();

        startBtn.Text = "Start";
        startBtn.Click += async (_, __) => await StartQueueAsync();

        stopBtn.Text = "Stop";
        stopBtn.Enabled = false;
        stopBtn.Click += (_, __) => _encodeCts?.Cancel();

        top.Controls.Add(presetBox);
        top.Controls.Add(outFolder);
        top.Controls.Add(pickOutBtn);
        top.Controls.Add(addBtn);
        top.Controls.Add(removeBtn);
        top.Controls.Add(startBtn);
        top.Controls.Add(stopBtn);

        root.Controls.Add(top, 0, 0);

        grid.Dock = DockStyle.Fill;
        grid.AllowUserToAddRows = false;
        grid.ReadOnly = true;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.MultiSelect = true;
        grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        grid.RowHeadersVisible = false;

        grid.Columns.Add("file", "File");
        grid.Columns.Add("input", "Input Size");
        grid.Columns.Add("est", "Estimated");
        grid.Columns.Add("st", "Status");
        grid.Columns["st"].FillWeight = 140;

        root.Controls.Add(grid, 0, 1);

        var bottom = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8) };
        progress.Dock = DockStyle.Top;
        progress.Height = 20;
        status.Dock = DockStyle.Top;
        status.Height = 25;
        status.Text = "Ready";

        bottom.Controls.Add(status);
        bottom.Controls.Add(progress);
        root.Controls.Add(bottom, 0, 2);
    }
    private static bool IsHdr(Ffmpeg.MediaInfo info)
    {
        var trc = (info.ColorTransfer ?? "").ToLowerInvariant();
        var pri = (info.ColorPrimaries ?? "").ToLowerInvariant();

        if (trc.Contains("smpte2084")) return true;
        if (trc.Contains("arib-std-b67")) return true;
        if (pri.Contains("bt2020")) return true;

        return false;
    }

    private static string HdrToSdrFilter()
    {
        return "zscale=t=linear:npl=100,tonemap=tonemap=hable:desat=0," +
               "zscale=t=bt709:m=bt709:p=bt709,format=yuv420p";
    }

    private void LoadSettings()
    {
        outFolder.Text = !string.IsNullOrWhiteSpace(UserSettings.Default.OutputFolder)
            ? UserSettings.Default.OutputFolder
            : Environment.GetFolderPath(Environment.SpecialFolder.Desktop);

        presetBox.SelectedIndex =
            UserSettings.Default.SelectedPreset >= 0 &&
            UserSettings.Default.SelectedPreset < presetBox.Items.Count
                ? UserSettings.Default.SelectedPreset
                : 0;
    }

    private void SaveSettings()
    {
        UserSettings.Default.OutputFolder = outFolder.Text;
        UserSettings.Default.SelectedPreset = presetBox.SelectedIndex;
        UserSettings.Default.Save();
    }

    private int CalcThreads90()
    {
        int cores = Environment.ProcessorCount;
        return Math.Max(1, (int)Math.Floor(cores * 0.9));
    }

    private void AddFiles(object? sender, EventArgs e)
    {
        using var dlg = new OpenFileDialog
        {
            Multiselect = true,
            Filter = "Video|*.mp4;*.mov;*.mkv;*.avi;*.m4v;*.webm|All|*.*"
        };

        if (!string.IsNullOrWhiteSpace(UserSettings.Default.LastInputFolder) &&
            Directory.Exists(UserSettings.Default.LastInputFolder))
        {
            dlg.InitialDirectory = UserSettings.Default.LastInputFolder;
        }

        if (dlg.ShowDialog() != DialogResult.OK) return;

        var first = dlg.FileNames.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(first))
        {
            var dir = Path.GetDirectoryName(first);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                UserSettings.Default.LastInputFolder = dir;
                UserSettings.Default.Save();
            }
        }

        foreach (var f in dlg.FileNames)
        {
            var fi = new FileInfo(f);
            var job = new Job { InputPath = f, InputBytes = fi.Length };
            _jobs.Add(job);

            grid.Rows.Add(Path.GetFileName(f), ToHuman(fi.Length), "…", "Queued");
        }

        RestartLightEstimationForAllQueued();
    }

    private void RemoveSelected()
    {
        if (grid.SelectedRows.Count == 0) return;

        var rows = grid.SelectedRows.Cast<DataGridViewRow>()
            .Select(r => r.Index)
            .OrderByDescending(i => i)
            .ToList();

        foreach (var i in rows)
        {
            _jobs.RemoveAt(i);
            grid.Rows.RemoveAt(i);
        }
    }

    private void RestartLightEstimationForAllQueued()
    {
        _estimateCts?.Cancel();
        _estimateCts = new CancellationTokenSource();

        _ = Task.Run(async () =>
        {
            try
            {
                for (int i = 0; i < _jobs.Count; i++)
                {
                    _estimateCts.Token.ThrowIfCancellationRequested();

                    var st = GetCellText(i, 3);
                    if (st is "Encoding…" or "Done" || st.StartsWith("Error")) continue;

                    SetRow(i, statusText: "Probing…", estText: "…");

                    var job = _jobs[i];
                    job.Info = await Ffmpeg.GetMediaInfoAsync(job.InputPath);

                    var est = EstimateBytesFromInfo(job.Info, job.InputBytes, presetBox.SelectedIndex);
                    job.EstimatedBytes = est;

                    Invoke(() =>
                    {
                        SetRow(i, estText: est.HasValue ? ToHuman(est.Value) : "—", statusText: "Queued");
                        status.Text = "Ready";
                    });
                }
            }
            catch { }
        });
    }

    private long? EstimateBytesFromInfo(Ffmpeg.MediaInfo info, long inputBytes, int preset)
    {
        if (info.DurationSec <= 0) return null;

        if (preset == 2) return (long)(inputBytes * 0.50);

        double audioKbps = info.HasAudio ? 128.0 : 0.0;

        int w = info.Width > 0 ? info.Width : 1920;
        int h = info.Height > 0 ? info.Height : 1080;
        double fps = info.Fps > 0 ? info.Fps : 30;

        bool hdr = IsHdr(info);

        double baseBpp = preset == 0 ? 0.10 : 0.06; // x264/x265
        if (hdr) baseBpp *= 0.90;

        double estVideoBps = baseBpp * w * h * fps;

        if (info.VideoBitrateBps.HasValue && info.VideoBitrateBps.Value > 0)
        {
            double src = info.VideoBitrateBps.Value;
            double ratio = preset == 0 ? 0.55 : 0.40;
            if (hdr) ratio *= 0.92;

            double byRatio = src * ratio;

            estVideoBps = 0.65 * byRatio + 0.35 * estVideoBps;

            double min = src * 0.15;
            double max = src * 0.95;
            estVideoBps = Math.Clamp(estVideoBps, min, max);
        }

        double totalKbps = (estVideoBps / 1000.0) + audioKbps;
        double estBytes = (totalKbps * 1000.0 / 8.0) * info.DurationSec;

        estBytes *= 1.02;
        return (long)estBytes;
    }

    private async Task StartQueueAsync()
    {
        if (_jobs.Count == 0) return;

        _estimateCts?.Cancel();

        startBtn.Enabled = false;
        stopBtn.Enabled = true;
        addBtn.Enabled = false;
        removeBtn.Enabled = false;

        _encodeCts = new CancellationTokenSource();

        long totalInputBytes = _jobs.Sum(j => j.InputBytes);
        long completedInputBytes = 0;

        progress.Value = 0;

        try
        {
            for (int i = 0; i < _jobs.Count; i++)
            {
                _encodeCts.Token.ThrowIfCancellationRequested();

                var st = GetCellText(i, 3);
                if (st is "Done" || st.StartsWith("Error")) continue;

                var job = _jobs[i];

                SetRow(i, statusText: "Probing…");
                status.Text = $"Probing {i + 1}/{_jobs.Count}: {Path.GetFileName(job.InputPath)}";

                if (job.Info is null)
                    job.Info = await Ffmpeg.GetMediaInfoAsync(job.InputPath);

                job.OutputPath = Path.Combine(
                    outFolder.Text,
                    Path.GetFileNameWithoutExtension(job.InputPath) + "_compressed.mp4");

                SetRow(i, statusText: "Encoding…");
                status.Text = $"Encoding {i + 1}/{_jobs.Count}: {Path.GetFileName(job.InputPath)}";

                int exit = await Ffmpeg.RunWithProgressAsync(
                    BuildArgs(job),
                    job.Info.DurationSec,
                    p =>
                    {
                        long doneBytes = completedInputBytes + (long)Math.Round(p * job.InputBytes);
                        int percent = totalInputBytes > 0
                            ? (int)Math.Clamp(Math.Round(doneBytes * 100.0 / totalInputBytes), 0, 100)
                            : 0;

                        Invoke(() =>
                        {
                            progress.Value = percent;
                            status.Text =
                                $"Encoding {i + 1}/{_jobs.Count}: {Path.GetFileName(job.InputPath)}  " +
                                $"({ToHuman(doneBytes)} / {ToHuman(totalInputBytes)})";
                        });
                    },
                    _encodeCts.Token);

                if (exit == 0)
                {
                    var outFi = new FileInfo(job.OutputPath);
                    SetRow(i, statusText: "Done", estText: ToHuman(outFi.Length));
                }
                else
                {
                    SetRow(i, statusText: $"Error ({exit})");
                }

                completedInputBytes += job.InputBytes;

                Invoke(() =>
                {
                    int percent = totalInputBytes > 0
                        ? (int)Math.Clamp(Math.Round(completedInputBytes * 100.0 / totalInputBytes), 0, 100)
                        : 0;
                    progress.Value = percent;
                });
            }

            status.Text = "All done";
        }
        catch (OperationCanceledException)
        {
            status.Text = "Stopped";
        }
        finally
        {
            startBtn.Enabled = true;
            stopBtn.Enabled = false;
            addBtn.Enabled = true;
            removeBtn.Enabled = true;

            RestartLightEstimationForAllQueued();
        }
    }

    private string BuildArgs(Job job)
    {
        int threads = CalcThreads90();
        var input = job.InputPath;
        var output = job.OutputPath;
        var info = job.Info!;
        bool hdr = IsHdr(info);
        string vf = hdr
            ? $"-vf \"{HdrToSdrFilter()}\" -color_primaries bt709 -color_trc bt709 -colorspace bt709 "
            : "";

        return presetBox.SelectedIndex switch
        {
            0 => $"-y -hide_banner -loglevel error -i \"{input}\" -threads {threads} -movflags +faststart " +
                 $"{vf}" +
                 "-c:v libx264 -preset veryfast -crf 23 -pix_fmt yuv420p -c:a aac -b:a 128k " +
                 $"\"{output}\"",

            1 => $"-y -hide_banner -loglevel error -i \"{input}\" -threads {threads} -movflags +faststart " +
                 $"{vf}" +
                 "-c:v libx265 -preset medium -crf 28 -pix_fmt yuv420p -c:a aac -b:a 128k " +
                 $"\"{output}\"",

            2 => BuildExact50(job, threads, vf),

            _ => throw new InvalidOperationException("Unknown preset")
        };
    }

    private string BuildExact50(Job job, int threads, string vf)
    {
        var info = job.Info!;
        var targetBytes = job.InputBytes * 0.50;
        var targetBits = targetBytes * 8.0;

        var totalKbps = (targetBits / info.DurationSec) / 1000.0;
        var videoKbps = Math.Max(300, totalKbps - (info.HasAudio ? 128 : 0));

        return $"-y -hide_banner -loglevel error -i \"{job.InputPath}\" -threads {threads} -movflags +faststart " +
               $"{vf}" +
               $"-c:v libx265 -preset medium -b:v {Math.Round(videoKbps)}k -pix_fmt yuv420p " +
               (info.HasAudio ? "-c:a aac -b:a 128k " : "-an ") +
               $"\"{job.OutputPath}\"";
    }
    private string GetCellText(int row, int col)
        => grid.Rows[row].Cells[col].Value?.ToString() ?? "";

    private void SetRow(int i, string? estText = null, string? statusText = null)
    {
        if (i < 0 || i >= grid.Rows.Count) return;
        if (estText != null) grid.Rows[i].Cells[2].Value = estText;
        if (statusText != null) grid.Rows[i].Cells[3].Value = statusText;
    }

    private static string ToHuman(long bytes)
    {
        string[] suf = { "B", "KB", "MB", "GB", "TB" };
        double b = bytes;
        int i = 0;
        while (b >= 1024 && i < suf.Length - 1) { b /= 1024; i++; }
        return $"{b:0.##} {suf[i]}";
    }

    private class Job
    {
        public string InputPath { get; set; } = "";
        public string OutputPath { get; set; } = "";
        public long InputBytes { get; set; }
        public Ffmpeg.MediaInfo? Info { get; set; }
        public long? EstimatedBytes { get; set; }
    }
}
