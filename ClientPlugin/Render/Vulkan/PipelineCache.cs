using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Vulkan;

// One VkPipelineCache for every pipeline the renderer creates, persisted to disk so the driver's shader
// compilation is skipped on later starts. The driver validates the header (vendor, device, driver UUID) and
// starts empty when the file belongs to another GPU or driver. LinuxCompat ends the process with Kill() (no
// dispose), so the cache is written whenever it grew (polled from the frame loop) and again on dispose.
// VULKAN_NO_PIPELINE_CACHE=1 disables loading and saving.
internal sealed unsafe class PipelineCache : IDisposable
{
    private const double SaveIntervalSeconds = 20;

    private readonly VulkanDevice device;
    private readonly string path;
    private readonly Stopwatch sinceCheck = Stopwatch.StartNew();
    private nuint savedSize;
    private Task saving = Task.CompletedTask;

    public VkPipelineCache Handle { get; private set; }

    public PipelineCache(VulkanDevice device, string path)
    {
        this.device = device;
        this.path = Environment.GetEnvironmentVariable("VULKAN_NO_PIPELINE_CACHE") == "1" ? null : path;

        byte[] initial = null;
        try
        {
            if (this.path != null && File.Exists(this.path))
            {
                initial = File.ReadAllBytes(this.path);
                // VkPipelineCacheHeaderVersionOne is 32 bytes; anything shorter is not a cache file.
                if (initial.Length < 32 || BitConverter.ToUInt32(initial, 0) < 32)
                    initial = null;
            }
        }
        catch (Exception e)
        {
            RenderLog.Warning($"Pipeline cache {this.path} not loaded: {e.Message}");
            initial = null;
        }

        fixed (byte* data = initial)
        {
            var info = new VkPipelineCacheCreateInfo
            {
                initialDataSize = (nuint)(initial?.Length ?? 0),
                pInitialData = data,
            };
            VkPipelineCache cache;
            var result = device.Api.vkCreatePipelineCache(&info, null, &cache);
            if (result != VkResult.Success && initial != null)
            {
                // A driver that rejects the data instead of ignoring it: start empty.
                info.initialDataSize = 0;
                info.pInitialData = null;
                result = device.Api.vkCreatePipelineCache(&info, null, &cache);
            }
            result.CheckResult("vkCreatePipelineCache");
            Handle = cache;
        }

        savedSize = CurrentSize();
        if (this.path != null)
            RenderLog.Info(initial != null
                ? $"Pipeline cache loaded: {this.path} ({initial.Length / 1024} KB file, {savedSize / 1024} KB accepted)"
                : $"Pipeline cache: {this.path} (new)");
    }

    private nuint CurrentSize()
    {
        nuint size = 0;
        device.Api.vkGetPipelineCacheData(Handle, &size, null);
        return size;
    }

    // Called once per frame; writes the cache in the background when it grew since the last save.
    public void SaveIfGrown()
    {
        if (path == null || Handle.IsNull || sinceCheck.Elapsed.TotalSeconds < SaveIntervalSeconds || !saving.IsCompleted)
            return;

        sinceCheck.Restart();
        Save(background: true);
    }

    private void Save(bool background)
    {
        try
        {
            var size = CurrentSize();
            if (size == 0 || size == savedSize)
                return;

            var data = new byte[(int)size];
            fixed (byte* p = data)
            {
                var result = device.Api.vkGetPipelineCacheData(Handle, &size, p);
                if (result != VkResult.Success)
                    return;
            }

            savedSize = size;
            var length = (int)size;
            void Write()
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
                    // Write then rename: a kill during the write must not leave a truncated cache.
                    var temporary = path + ".tmp";
                    using (var stream = File.Create(temporary))
                        stream.Write(data, 0, length);
                    File.Move(temporary, path, true);
                    RenderLog.Info($"Pipeline cache saved ({length / 1024} KB)");
                }
                catch (Exception e)
                {
                    RenderLog.Warning($"Pipeline cache {path} not saved: {e.Message}");
                }
            }

            if (background)
                saving = Task.Run(Write);
            else
                Write();
        }
        catch (Exception e)
        {
            RenderLog.Warning($"Pipeline cache not saved: {e.Message}");
        }
    }

    public void Dispose()
    {
        if (Handle.IsNull)
            return;

        saving.Wait();
        if (path != null)
            Save(background: false);
        device.Api.vkDestroyPipelineCache(Handle, null);
        Handle = VkPipelineCache.Null;
    }
}
