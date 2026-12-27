namespace PCL.Network;

public sealed class NetManager
{
    private static readonly Lazy<NetManager> _instance = new(() => new NetManager());
    public static NetManager Instance => _instance.Value;

    public Dictionary<string, DownloadFile> Files { get; } = new();
    public object LockFiles { get; } = new();
    public ModBase.SafeList<PCL.Network.Loaders.LoaderDownload> Tasks { get; } = new();
    public object LockRemain { get; } = new();
    public int FileRemain
    {
        get
        {
            lock (LockFiles)
                return Files.Values.Count(file => file.State != NetState.Finished);
        }
    }
    public object LockDone { get; } = new();
    public long DownloadDone
    {
        get
        {
            lock (LockDone)
                return field;
        }
        set
        {
            lock (LockDone)
                field = value;
        }
    }

    public long Speed
    {
        get
        {
            lock (LockFiles)
                return Files.Values.Sum(file => file.Speed);
        }
    }

    public int ThreadCount
    {
        get
        {
            lock (LockFiles)
                return Files.Values.Sum(file => file.ActiveThreads);
        }
    }

    public void Start(PCL.Network.Loaders.LoaderDownload task)
    {
        lock (LockFiles)
        {
            Tasks.Remove(task);
            Tasks.Add(task);
            foreach (var file in task.files)
                Files.TryAdd(file.LocalPath, file);
        }
    }

    public void Finish(PCL.Network.Loaders.LoaderDownload task)
    {
        lock (LockFiles)
        {
            if (!Tasks.Remove(task)) return;
            foreach (var file in task.files)
            {
                if (Files.TryGetValue(file.LocalPath, out var current) && ReferenceEquals(file, current))
                    Files.Remove(file.LocalPath);
            }

            // 同一路径可能仍由其他加载器使用，取消排队任务不能让活动下载从统计中消失。
            foreach (var active in Tasks)
                foreach (var file in active.files)
                    Files.TryAdd(file.LocalPath, file);
        }
    }
}
