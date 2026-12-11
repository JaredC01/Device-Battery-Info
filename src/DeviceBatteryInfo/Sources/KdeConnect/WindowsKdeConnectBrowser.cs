using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DeviceBatteryInfo.Sources.KdeConnect;

[SupportedOSPlatform("windows")]
internal sealed class WindowsKdeConnectBrowser : IKdeConnectBrowser
{
    private const int DnsRequestPending = 9506;
    private const int DnsFreeRecordList = 1;
    private const ushort TypeA = 1;
    private const ushort TypePtr = 12;
    private const ushort TypeTxt = 16;
    private const ushort TypeSrv = 33;
    private const ushort TypeAaaa = 28;

    private static readonly ConcurrentDictionary<nint, ConcurrentQueue<MdnsRecord>> Browses = new();
    private static readonly BrowseCallback OnBrowseDelegate = OnBrowse;
    private static readonly nint OnBrowsePointer = Marshal.GetFunctionPointerForDelegate(OnBrowseDelegate);
    private static long _nextBrowse;

    public async Task<IReadOnlyList<KdeConnectAnnouncement>> BrowseAsync(
        TimeSpan window,
        CancellationToken cancellationToken
    )
    {
        var id = (nint)Interlocked.Increment(ref _nextBrowse);
        var records = new ConcurrentQueue<MdnsRecord>();
        Browses[id] = records;
        var name = Marshal.StringToHGlobalUni(KdeConnectAnnouncements.ServiceName);
        var cancel = Marshal.AllocHGlobal(IntPtr.Size);
        try
        {
            var request = new BrowseRequest
            {
                Version = 1,
                QueryName = name,
                Callback = OnBrowsePointer,
                Context = id,
            };
            var status = DnsServiceBrowse(ref request, cancel);
            if (status != DnsRequestPending)
            {
                throw new KdeConnectException($"DnsServiceBrowse failed with {status}.");
            }

            try
            {
                await Task.Delay(window, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _ = DnsServiceBrowseCancel(cancel);
            }
        }
        finally
        {
            Browses.TryRemove(id, out _);
            Marshal.FreeHGlobal(cancel);
            Marshal.FreeHGlobal(name);
        }

        return KdeConnectAnnouncements.Assemble(records);
    }

    // Offsets into DNS_RECORDW on 64-bit Windows; Data starts at 32.
    private static void OnBrowse(uint status, nint context, nint record)
    {
        try
        {
            if (!Browses.TryGetValue(context, out var records))
            {
                return;
            }

            for (var r = record; r != 0 && records.Count < KdeConnectAnnouncements.MaxRecords; r = Marshal.ReadIntPtr(r))
            {
                var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(r, 8)) ?? "";
                var type = (ushort)Marshal.ReadInt16(r, 16);
                var data = r + 32;
                MdnsRecord? parsed = type switch
                {
                    TypePtr => new MdnsPointer(name, Marshal.PtrToStringUni(Marshal.ReadIntPtr(data)) ?? ""),
                    TypeSrv => new MdnsService(
                        name,
                        Marshal.PtrToStringUni(Marshal.ReadIntPtr(data)) ?? "",
                        (ushort)Marshal.ReadInt16(data, 12)
                    ),
                    TypeTxt => new MdnsText(
                        name,
                        [
                            .. Enumerable
                                .Range(0, Marshal.ReadInt32(data))
                                .Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(data, 8 + i * IntPtr.Size)) ?? ""),
                        ]
                    ),
                    TypeA => new MdnsAddress(name, new IPAddress((uint)Marshal.ReadInt32(data))),
                    TypeAaaa => new MdnsAddress(name, new IPAddress(ReadBytes(data, 16))),
                    _ => null,
                };
                if (parsed is not null)
                {
                    records.Enqueue(parsed);
                }
            }
        }
        finally
        {
            if (record != 0)
            {
                DnsRecordListFree(record, DnsFreeRecordList);
            }
        }
    }

    private static byte[] ReadBytes(nint source, int count)
    {
        var bytes = new byte[count];
        Marshal.Copy(source, bytes, 0, count);
        return bytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BrowseRequest
    {
        public uint Version;
        public uint InterfaceIndex;
        public nint QueryName;
        public nint Callback;
        public nint Context;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void BrowseCallback(uint status, nint context, nint record);

    [DllImport("dnsapi.dll")]
    private static extern int DnsServiceBrowse(ref BrowseRequest request, nint cancel);

    [DllImport("dnsapi.dll")]
    private static extern int DnsServiceBrowseCancel(nint cancel);

    [DllImport("dnsapi.dll")]
    private static extern void DnsRecordListFree(nint list, int freeType);
}
