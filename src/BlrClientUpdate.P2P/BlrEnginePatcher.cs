using System.Buffers.Binary;
using System.Text;

namespace BlrClientUpdate.P2P;

public sealed record PatchEntry(uint Address, byte[] Original, byte[] Patched, string Description);

public sealed record RegionHostSlot(uint Address, string ExpectedHost, int MaxChars);

public class JobTimeoutException : TimeoutException
{
    public JobTimeoutException(string message) : base(message)
    {
    }
}

public sealed class JobCancelledException : JobTimeoutException
{
    public JobCancelledException(string message) : base(message)
    {
    }
}

/// <summary>
/// BLR.exe v1.40 (depot 209871) in-memory byte patcher, <c>FEngineLoop::Tick</c> code cave, and
/// game-thread job executor (C# port of <c>blr-node/blr_node/game/engine.py</c>).
/// </summary>
public sealed class BlrEnginePatcher
{
    public const uint ImageBase = 0x00400000;
    public const uint ImageTextCheckAddress = 0x00401000;
    public const byte ImageTextCheckByte = 0xE9;

    public const uint GEngine = 0x0146762C;
    public const uint GWorld = 0x0146AF90;
    public const uint GIsServer = 0x013A5380;
    public const uint GNames = 0x0140D4D8;
    public const uint GObjects = 0x0144F7F0;

    public const uint TickSite = 0x00C56111;
    public static readonly byte[] TickSiteOriginal = Convert.FromHexString("8b8234010000");
    public const uint GEngineTickSlot = 0x134;

    public const uint IatTimeGetTime = 0x010CBAAC;
    public const uint IatSleep = 0x010CB12C;

    public const uint UGameEngineExec = 0x0071CB40;
    public const byte GEngineFExec = 0x3C;
    public const uint GEngineDlcManager = 0x6F4;
    public const uint InstallDlcSlot = 0x134;
    public const uint GEngineLastUrl = 0x638;
    public const uint GEngineCreateNetDriverSlot = 0x18C;
    public const uint NetDriverInitListenSlot = 0x14C;
    public const byte NetDriverNotify = 0x54;
    public const byte NetDriverObjectNotify = 0x40;
    public const byte NetDriverMasterMap = 0x58;
    public const uint PackageMapAddNetPackages = 0x004552C0;

    public const uint FindFunctionChecked = 0x00488700;
    public const uint ProcessEventSlot = 0x10C;
    public const uint FunctionKeyTable = 0x0144F7C4;
    public const uint FunctionKeyIndex = 0x01378E7C;
    public const uint ParmsKeyTable = 0x0144F7C8;
    public const uint ParmsKeyIndex = 0x01378E80;

    public const uint GetWorldInfoAddr = 0x009216D0;
    public const uint WorldNetDriver = 0xD8;
    public const byte WorldNotify = 0x3C;
    public const uint WorldPersistentLevel = 0x50;
    public const uint LevelActors = 0x3C;
    public const uint NetObjectNotifies = 0x013C47B8;
    public const uint TArrayPtrAddItem = 0x0088EFD0;
    public const byte NmDedicatedServer = 1;

    // Agent remote block layout (4 KiB page-aligned for strict W^X, zero PAGE_EXECUTE_READWRITE pages):
    //   Page 0 (0x0000..0x0FFF): RW data (mailbox, ticks, frame limiter, NullDevice object & vtable)
    //   Page 1 (0x1000..0x1FFF): RX static code (tick cave + NullDevice stubs, sealed PAGE_EXECUTE_READ)
    //   Page 2 (0x2000..0x2FFF): RX job code (flipped RW only while Mailbox == 0, then sealed PAGE_EXECUTE_READ)
    //   Pages 3..15 (0x3000..0xFFFF): RW job data
    public const uint MailboxOffset = 0x0;
    public const uint TicksOffset = 0x4;
    public const uint LastMsOffset = 0x8;
    public const uint PeriodMsOffset = 0xC;
    public const uint NullDeviceOffset = 0x200;
    public const uint CaveOffset = 0x1000;
    public const uint NullStubsOffset = 0x1100;
    public const uint JobOffset = 0x2000;
    public const uint JobDataOffset = 0x3000;
    public const int PageSize = 0x1000;
    public const int BlockSize = 0x10000;
    public const int CodeCapacity = (int)(JobDataOffset - JobOffset);
    public const int DataCapacity = (int)(BlockSize - JobDataOffset);

    public static IReadOnlyList<PatchEntry> Patches { get; } =
    [
        new(0x00C59A1F,
            Convert.FromHexString("89357c533a01"),
            Convert.FromHexString("891d7c533a01"),
            "regular game startup: GIsClient = 0 (dedicated, no viewport)"),
        new(0x00454E7A,
            Convert.FromHexString("7404"),
            Convert.FromHexString("9090"),
            "export filter: also load exports marked NeedsLoadForClient"),
        new(0x00468EBD,
            Convert.FromHexString("7416"),
            Convert.FromHexString("9090"),
            "linker load context: always include LoadForClient"),
        new(0x00BB57E1,
            Convert.FromHexString("751a"),
            Convert.FromHexString("9090"),
            "GFx movie lookup: always 'no movie'"),
        new(0x00BB5E58,
            Convert.FromHexString("0f845f070000"),
            Convert.FromHexString("e96007000090"),
            "GFx movie load: skip (needs a client viewport)"),
        new(0x00BE73B8,
            Convert.FromHexString("7417"),
            Convert.FromHexString("9090"),
            "QueryBasicProfile: only own profile unless GIsServer; the server asks for its players'"),
        new(0x00BF8EE7,
            Convert.FromHexString("0fb606"),
            Convert.FromHexString("31c090"),
            "OnlineSubsystemPW::Init: force Region 0 (USWest) so BuildRegionTable uses patched shim hosts"),
        new(0x00B7FEA8,
            Convert.FromHexString("e863c00400"),
            Convert.FromHexString("e82397f8ff"),
            "TcpNetDriver::InitListen: stubbed base call -> base InitConnect (loads NetConnectionClass, sets Notify)"),
        new(0x00C54961,
            Convert.FromHexString("5368800000006a025353680000004068c8374901c705c43749"),
            Convert.FromHexString("c705c4374901010000008bac241c02000083cfffe9a8000000"),
            "CreateMiniDump: skip .dmp/_FULL.dmp writes, keep .txt stack unwind"),
        new(0x00C54AE0,
            Convert.FromHexString("7442"),
            Convert.FromHexString("eb42"),
            "CreateMiniDump: never launch BLRCrashReporter.exe on headless nodes")
    ];

    public static IReadOnlyList<RegionHostSlot> RegionHosts { get; } =
    [
        new(0x01239168, "auth.blwest1.perfectworld.com", 29),
        new(0x012391A4, "store.blwest1.perfectworld.com", 31),
        new(0x012391E4, "blwest1.perfectworld.com", 25),
        new(0x01239218, "chat.blwest1.perfectworld.com", 31)
    ];

    public static int MaxLoginHost { get; } = RegionHosts.Min(static r => r.MaxChars);

    private readonly Win32Process _proc;
    private readonly Func<bool> _isCancelled;
    private readonly object _jobLock = new();

    public BlrEnginePatcher(Win32Process proc, Func<bool>? isCancelled = null)
    {
        _proc = proc;
        _isCancelled = isCancelled ?? (() => false);
    }

    public uint BaseAddress { get; private set; }

    public Win32Process Process => _proc;

    /// <summary>
    /// Verifies every patch original byte sequence, <see cref="TickSiteOriginal"/>, and every
    /// <see cref="RegionHosts"/> UTF-16LE string directly against a stock <c>BLR.exe</c> PE file on disk.
    /// </summary>
    public static void VerifyPatchTableAgainstFile(string exePath)
    {
        byte[] file = File.ReadAllBytes(exePath);
        if (file.Length < 0x100 || file[0] != (byte)'M' || file[1] != (byte)'Z')
        {
            throw new InvalidDataException("Not a valid PE file.");
        }

        int peOffset = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(0x3C, 4));
        if (peOffset < 0 || peOffset + 0x18 > file.Length ||
            file[peOffset] != (byte)'P' || file[peOffset + 1] != (byte)'E')
        {
            throw new InvalidDataException("Missing PE signature.");
        }

        ushort numSections = BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(peOffset + 6, 2));
        ushort optSize = BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(peOffset + 20, 2));
        uint imageBase = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(peOffset + 24 + 28, 4));
        int sectionTable = peOffset + 24 + optSize;

        var sections = new List<(uint VirtualAddress, uint VirtualSize, uint RawPtr, uint RawSize)>(numSections);
        for (int i = 0; i < numSections; i++)
        {
            int off = sectionTable + i * 40;
            uint vSize = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(off + 8, 4));
            uint vAddr = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(off + 12, 4));
            uint rSize = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(off + 16, 4));
            uint rPtr = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(off + 20, 4));
            sections.Add((vAddr, vSize, rPtr, rSize));
        }

        ReadOnlySpan<byte> ReadVa(uint va, int len)
        {
            uint rva = checked(va - imageBase);
            foreach (var sec in sections)
            {
                uint span = Math.Max(sec.VirtualSize, sec.RawSize);
                if (rva >= sec.VirtualAddress && rva + (uint)len <= sec.VirtualAddress + span)
                {
                    int fileOff = checked((int)(sec.RawPtr + (rva - sec.VirtualAddress)));
                    return file.AsSpan(fileOff, len);
                }
            }

            throw new InvalidDataException($"VA 0x{va:X8} not mapped in PE sections.");
        }

        if (ReadVa(ImageTextCheckAddress, 1)[0] != ImageTextCheckByte)
        {
            throw new InvalidDataException($"Unexpected entry opcode at 0x{ImageTextCheckAddress:X8}.");
        }

        foreach (PatchEntry p in Patches)
        {
            if (p.Original.Length != p.Patched.Length)
            {
                throw new InvalidDataException($"Patch length mismatch at 0x{p.Address:X8}.");
            }

            ReadOnlySpan<byte> actual = ReadVa(p.Address, p.Original.Length);
            if (!actual.SequenceEqual(p.Original))
            {
                throw new InvalidDataException(
                    $"Patch mismatch at 0x{p.Address:X8} ({p.Description}): expected {Convert.ToHexString(p.Original)}, got {Convert.ToHexString(actual)}.");
            }
        }

        if (!ReadVa(TickSite, TickSiteOriginal.Length).SequenceEqual(TickSiteOriginal))
        {
            throw new InvalidDataException($"Tick site mismatch at 0x{TickSite:X8}.");
        }

        foreach (RegionHostSlot slot in RegionHosts)
        {
            byte[] expected = Encoding.Unicode.GetBytes(slot.ExpectedHost);
            if (!ReadVa(slot.Address, expected.Length).SequenceEqual(expected))
            {
                throw new InvalidDataException($"Region host mismatch at 0x{slot.Address:X8} ({slot.ExpectedHost}).");
            }
        }
    }

    public void ApplyPatches(string loginHost = "")
    {
        foreach (PatchEntry p in Patches)
        {
            byte[] current = _proc.Read(p.Address, p.Original.Length);
            if (!current.AsSpan().SequenceEqual(p.Original))
            {
                throw new InvalidOperationException(
                    $"Unexpected code at 0x{p.Address:X8} ({Convert.ToHexString(current)}); not BLR.exe v1.40?");
            }
        }

        if (!string.IsNullOrEmpty(loginHost))
        {
            if (loginHost.Length > MaxLoginHost)
            {
                throw new ArgumentException($"Login host '{loginHost}' is longer than {MaxLoginHost} characters.");
            }

            foreach (RegionHostSlot slot in RegionHosts)
            {
                byte[] expected = Encoding.Unicode.GetBytes(slot.ExpectedHost);
                byte[] current = _proc.Read(slot.Address, expected.Length);
                if (!current.AsSpan().SequenceEqual(expected))
                {
                    throw new InvalidOperationException(
                        $"Unexpected host string at 0x{slot.Address:X8}; not BLR.exe v1.40?");
                }
            }
        }

        foreach (PatchEntry p in Patches)
        {
            _proc.Write(p.Address, p.Patched);
        }

        if (!string.IsNullOrEmpty(loginHost))
        {
            byte[] hostBytes = Encoding.Unicode.GetBytes(loginHost);
            foreach (RegionHostSlot slot in RegionHosts)
            {
                byte[] padded = new byte[(slot.MaxChars + 1) * 2];
                Buffer.BlockCopy(hostBytes, 0, padded, 0, hostBytes.Length);
                _proc.Write(slot.Address, padded);
            }
        }
    }

    public void InstallHook(int tickRate)
    {
        byte[] current = _proc.Read(TickSite, TickSiteOriginal.Length);
        if (!current.AsSpan().SequenceEqual(TickSiteOriginal))
        {
            throw new InvalidOperationException("Tick site already patched or unexpected bytes.");
        }

        uint b = _proc.Alloc(BlockSize);
        BaseAddress = b;

        byte[] header = new byte[16];
        uint periodMs = tickRate > 0 ? (uint)(1000 / tickRate) : 0u;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12, 4), periodMs);
        _proc.Write(b, header);

        // Page 1 (0x1000..0x1FFF): static executable code (tick cave + NullDevice stubs), sealed PAGE_EXECUTE_READ.
        _proc.Write(b + CaveOffset, BuildTickCave(b));

        // Null FOutputDevice: dtor (ret 4), Serialize (ret 8), Flush/TearDown (ret)
        uint stubs = b + NullStubsOffset;
        _proc.Write(stubs, Convert.FromHexString("c20400c20800c3"));
        _proc.FlushIcache(b + CaveOffset, PageSize);
        _proc.Protect(b + CaveOffset, PageSize, Win32Process.PAGE_EXECUTE_READ);

        // Page 2 (0x2000..0x2FFF): dedicated job code page starts as RX and flips RW->RX per job.
        _proc.Protect(b + JobOffset, PageSize, Win32Process.PAGE_EXECUTE_READ);

        // Page 0 (0x0000..0x0FFF): NullDevice vtable & object remain RW data, pointing at Page 1 stubs.
        uint vtable = b + NullDeviceOffset + 0x20;
        byte[] vtableBytes = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(vtableBytes.AsSpan(0, 4), stubs);
        BinaryPrimitives.WriteUInt32LittleEndian(vtableBytes.AsSpan(4, 4), stubs + 3);
        for (int i = 2; i < 8; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(vtableBytes.AsSpan(i * 4, 4), stubs + 6);
        }
        _proc.Write(vtable, vtableBytes);

        byte[] nullObj = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(nullObj.AsSpan(0, 4), vtable);
        _proc.Write(b + NullDeviceOffset, nullObj);

        // mov eax, cave; nop -> followed by existing call eax
        byte[] patch = new byte[6];
        patch[0] = 0xB8;
        BinaryPrimitives.WriteUInt32LittleEndian(patch.AsSpan(1, 4), b + CaveOffset);
        patch[5] = 0x90;
        _proc.Write(TickSite, patch);
    }

    public static byte[] BuildTickCave(uint b)
    {
        using var ms = new MemoryStream(128);
        // Frame limiter
        ms.WriteByte(0xA1); WriteU32(ms, b + PeriodMsOffset);
        ms.Write([0x85, 0xC0, 0x74, 0x2E]); // test eax,eax; jz +46
        ms.Write([0x51, 0xFF, 0x15]); WriteU32(ms, IatTimeGetTime);
        ms.Write([0x8B, 0xD0, 0x2B, 0x15]); WriteU32(ms, b + LastMsOffset);
        ms.Write([0x8B, 0x0D]); WriteU32(ms, b + PeriodMsOffset);
        ms.Write([0x3B, 0xD1, 0x73, 0x0F]); // cmp edx,ecx; jae +15
        ms.Write([0x2B, 0xCA, 0x51, 0xFF, 0x15]); WriteU32(ms, IatSleep);
        ms.Write([0xFF, 0x15]); WriteU32(ms, IatTimeGetTime);
        ms.WriteByte(0xA3); WriteU32(ms, b + LastMsOffset);
        ms.WriteByte(0x59); // pop ecx

        // Mailbox job
        ms.WriteByte(0xA1); WriteU32(ms, b + MailboxOffset);
        ms.Write([0x85, 0xC0, 0x74, 0x0E]); // test eax,eax; jz +14
        ms.Write([0x60, 0xFF, 0xD0]); // pushad; call eax
        ms.Write([0xC7, 0x05]); WriteU32(ms, b + MailboxOffset); WriteU32(ms, 0);
        ms.WriteByte(0x61); // popad

        // Tick counter + tail jump to real GEngine->Tick
        ms.Write([0xFF, 0x05]); WriteU32(ms, b + TicksOffset);
        ms.Write([0x8B, 0x11, 0xFF, 0xA2]); WriteU32(ms, GEngineTickSlot);
        return ms.ToArray();
    }

    public uint GetTicks() => _proc.ReadU32(BaseAddress + TicksOffset);

    public uint GetGEngine() => _proc.ReadU32(GEngine);

    public uint GetGWorld() => _proc.ReadU32(GWorld);

    public uint GetNetDriver()
    {
        uint world = GetGWorld();
        return world != 0 ? _proc.ReadU32(world + WorldNetDriver) : 0u;
    }

    public uint GetWorldInfo()
    {
        uint world = GetGWorld();
        uint level = world != 0 ? _proc.ReadU32(world + WorldPersistentLevel) : 0u;
        uint actors = level != 0 ? _proc.ReadU32(level + LevelActors) : 0u;
        return actors != 0 ? _proc.ReadU32(actors) : 0u;
    }

    public void RunJob(byte[] code, byte[]? data = null, TimeSpan? timeout = null, Action? prepare = null)
    {
        if (code.Length > CodeCapacity)
        {
            throw new ArgumentException($"Job code is {code.Length} bytes; capacity is {CodeCapacity}.");
        }

        if (data is not null && data.Length > DataCapacity)
        {
            throw new ArgumentException($"Job data is {data.Length} bytes; capacity is {DataCapacity}.");
        }

        TimeSpan effectiveTimeout = timeout ?? TimeSpan.FromSeconds(30);
        DateTime deadline = DateTime.UtcNow + effectiveTimeout;
        uint b = BaseAddress;

        using (AcquireJobLock(deadline))
        {
            while (_proc.ReadU32(b + MailboxOffset) != 0)
            {
                if (_isCancelled())
                {
                    throw new JobCancelledException("Stopping.");
                }

                if (DateTime.UtcNow > deadline || !_proc.IsAlive())
                {
                    throw new JobTimeoutException("Previous job still pending.");
                }

                Thread.Sleep(10);
            }

            prepare?.Invoke();
            if (data is { Length: > 0 })
            {
                _proc.Write(b + JobDataOffset, data);
            }

            _proc.WriteExecutablePage(b + JobOffset, PageSize, code);
            _proc.Write(b + MailboxOffset, PackU32(b + JobOffset));

            while (_proc.ReadU32(b + MailboxOffset) != 0)
            {
                if (_isCancelled() || DateTime.UtcNow > deadline || !_proc.IsAlive())
                {
                    try
                    {
                        _proc.Write(b + MailboxOffset, PackU32(0));
                    }
                    catch
                    {
                        // Best-effort withdrawal.
                    }

                    if (_isCancelled())
                    {
                        throw new JobCancelledException("Stopping.");
                    }

                    throw new JobTimeoutException("Game thread did not run the job.");
                }

                Thread.Sleep(20);
            }
        }
    }

    public bool MarkDedicated()
    {
        uint info = GetWorldInfo();
        if (info == 0)
        {
            return false;
        }

        _proc.Write(info + 0x418, [NmDedicatedServer]);
        return true;
    }

    public void MarkServer()
    {
        _proc.Write(GIsServer, PackU32(1));
    }

    public void Exec(string command)
    {
        uint b = BaseAddress;
        using var ms = new MemoryStream(32);
        ms.WriteByte(0x68); WriteU32(ms, b + NullDeviceOffset);
        ms.WriteByte(0x68); WriteU32(ms, b + JobDataOffset);
        ms.Write([0x8B, 0x0D]); WriteU32(ms, GEngine);
        ms.Write([0x83, 0xC1, GEngineFExec]);
        ms.WriteByte(0xB8); WriteU32(ms, UGameEngineExec);
        ms.Write([0xFF, 0xD0, 0xC3]);

        byte[] data = Encoding.Unicode.GetBytes(command + "\0");
        RunJob(ms.ToArray(), data, TimeSpan.FromSeconds(120));
    }

    /// <summary>
    /// Calls <c>UObject::ProcessEvent(FindFunctionChecked(nameIndex), parms, 0)</c> on the object placed
    /// in <c>esi</c> by <paramref name="targetLoadEsi"/>, applying BLR v1.40's dual-XOR pointer obfuscation
    /// on both <c>UFunction*</c> (<c>0x144F7C4</c>/<c>0x1378E7C</c>) and non-null <c>Parms*</c>
    /// (<c>0x144F7C8</c>/<c>0x1378E80</c>).
    /// </summary>
    public byte[] CallEvent(byte[] targetLoadEsi, int nameIndex, byte[]? parms = null, TimeSpan? timeout = null)
    {
        uint b = BaseAddress;
        TimeSpan effectiveTimeout = timeout ?? TimeSpan.FromSeconds(90);

        using var ms = new MemoryStream(128);
        ms.WriteByte(0x56); // push esi
        ms.Write(targetLoadEsi);
        ms.Write([0x85, 0xF6, 0x75, 0x02, 0x5E, 0xC3]); // test esi,esi; jnz +2; pop esi; ret

        // Push Result = 0
        ms.Write([0x6A, 0x00]);

        // Push encrypted Parms pointer (or 0 if null)
        if (parms is { Length: > 0 })
        {
            ms.WriteByte(0xB8); WriteU32(ms, b + JobDataOffset);
            ms.Write([0x8B, 0x0D]); WriteU32(ms, ParmsKeyTable);
            ms.Write([0x8B, 0x15]); WriteU32(ms, ParmsKeyIndex);
            ms.Write([0x33, 0x04, 0x91]); // xor eax, [ecx+edx*4]
            ms.WriteByte(0x50); // push enc_parms
        }
        else
        {
            ms.Write([0x6A, 0x00]); // push 0
        }

        // FindFunctionChecked(nameIndex, 0, 0)
        ms.Write([0x6A, 0x00, 0x6A, 0x00, 0x68]); WriteU32(ms, unchecked((uint)nameIndex));
        ms.Write([0x8B, 0xCE, 0xB8]); WriteU32(ms, FindFunctionChecked);
        ms.Write([0xFF, 0xD0]);

        // XOR UFunction* with function key table
        ms.Write([0x8B, 0x0D]); WriteU32(ms, FunctionKeyTable);
        ms.Write([0x8B, 0x15]); WriteU32(ms, FunctionKeyIndex);
        ms.Write([0x33, 0x04, 0x91]); // xor eax, [ecx+edx*4]

        // push enc_func; mov ecx, esi; mov edx, [esi]; call [edx + ProcessEventSlot]
        ms.Write([0x50, 0x8B, 0xCE, 0x8B, 0x16, 0xFF, 0x92]); WriteU32(ms, ProcessEventSlot);
        ms.Write([0x5E, 0xC3]); // pop esi; ret

        byte[] code = ms.ToArray();
        using (AcquireJobLock(DateTime.UtcNow + effectiveTimeout + TimeSpan.FromSeconds(10)))
        {
            RunJob(code, parms, effectiveTimeout);
            return parms is { Length: > 0 } ? _proc.Read(b + JobDataOffset, parms.Length) : [];
        }
    }

    public byte[] CallOnObject(uint objectAddress, int nameIndex, byte[]? parms = null, TimeSpan? timeout = null)
    {
        byte[] target = new byte[5];
        target[0] = 0xBE; // mov esi, imm32
        BinaryPrimitives.WriteUInt32LittleEndian(target.AsSpan(1, 4), objectAddress);
        return CallEvent(target, nameIndex, parms, timeout);
    }

    public void RefreshDlc(int nameIndex)
    {
        using var ms = new MemoryStream(16);
        ms.WriteByte(0xA1); WriteU32(ms, GEngine);
        ms.Write([0x8B, 0xB0]); WriteU32(ms, GEngineDlcManager);
        CallEvent(ms.ToArray(), nameIndex);
    }

    /// <summary>Loads one mod with exactly these files (<c>InstallDLC</c> of the game's content manager).</summary>
    public void InstallMod(string name, string folder, IReadOnlyList<string> files)
    {
        const int contentSize = 0x4C;
        var data = new MemoryStream();
        data.Write(new byte[contentSize]);
        uint At(long offset) => BaseAddress + JobDataOffset + (uint)offset;

        byte[] Array(uint address, int count)
        {
            byte[] raw = new byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(raw, count == 0 ? 0 : address);
            BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(4), count);
            BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(8), count);
            return raw;
        }

        byte[] Text(string text)
        {
            uint address = At(data.Position);
            data.Write(Encoding.Unicode.GetBytes(text + "\0\0"));
            return Array(address, text.Length + 1);
        }

        byte[] Texts(IEnumerable<string> texts)
        {
            byte[][] items = [.. texts.Select(Text)];
            data.Write(new byte[-data.Position & 3]);
            uint address = At(data.Position);
            data.Write([.. items.SelectMany(static i => i)]);
            return Array(address, items.Length);
        }

        byte[] content = new byte[contentSize];
        content[0] = 1;
        Text(name).CopyTo(content, 0x10);
        Text(folder).CopyTo(content, 0x28);
        Texts(files.Where(static f => f.EndsWith(".upk", StringComparison.OrdinalIgnoreCase))).CopyTo(content, 0x34);
        Texts(files.Where(static f => !f.EndsWith(".upk", StringComparison.OrdinalIgnoreCase))).CopyTo(content, 0x40);
        data.Position = 0;
        data.Write(content);

        using var code = new MemoryStream(32);
        code.WriteByte(0xA1); WriteU32(code, GEngine);
        code.Write([0x8B, 0x88]); WriteU32(code, GEngineDlcManager); // mov ecx, [eax + DLCManager]
        code.WriteByte(0x68); WriteU32(code, At(0));
        code.Write([0x8B, 0x01, 0xFF, 0x90]); WriteU32(code, InstallDlcSlot); // mov eax, [ecx]; call [eax + slot]
        code.WriteByte(0xC3);
        RunJob(code.ToArray(), data.ToArray(), TimeSpan.FromSeconds(60));
    }

    public byte[] CallOnGame(int nameIndex, int gameOffset, byte[]? parms = null, TimeSpan? timeout = null)
        => CallOnWorldField(gameOffset, nameIndex, parms, timeout);

    public byte[] CallOnWorldField(int fieldOffset, int nameIndex, byte[]? parms = null, TimeSpan? timeout = null)
    {
        using var ms = new MemoryStream(32);
        ms.Write([0x6A, 0x00, 0x8B, 0x0D]); WriteU32(ms, GWorld);
        ms.WriteByte(0xB8); WriteU32(ms, GetWorldInfoAddr);
        ms.Write([0xFF, 0xD0, 0x8B, 0xB0]); WriteU32(ms, unchecked((uint)fieldOffset));
        return CallEvent(ms.ToArray(), nameIndex, parms, timeout);
    }

    public bool LoginServer(int gameOffset, int onlineSubOffset, string user, string password)
    {
        uint b = BaseAddress;
        byte[] userBytes = Encoding.Unicode.GetBytes(user + "\0");
        byte[] passBytes = Encoding.Unicode.GetBytes(password + "\0");

        uint nameFs = b + JobDataOffset;
        uint passFs = b + JobDataOffset + 0x0C;
        uint resultAddr = b + JobDataOffset + 0x20;
        uint stringsAddr = b + JobDataOffset + 0x40;

        byte[] data = new byte[0x40 + userBytes.Length + passBytes.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x00, 4), stringsAddr);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x04, 4), user.Length + 1);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x08, 4), user.Length + 1);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x0C, 4), stringsAddr + (uint)userBytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x10, 4), password.Length + 1);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x14, 4), password.Length + 1);
        Buffer.BlockCopy(userBytes, 0, data, 0x40, userBytes.Length);
        Buffer.BlockCopy(passBytes, 0, data, 0x40 + userBytes.Length, passBytes.Length);

        byte[] body;
        using (var bms = new MemoryStream(48))
        {
            bms.Write([0x6A, 0x00, 0x68]); WriteU32(bms, passFs);
            bms.WriteByte(0x68); WriteU32(bms, nameFs);
            bms.Write([0x6A, 0x00, 0x8B, 0xCE, 0x8B, 0x01, 0xFF, 0x90]); WriteU32(bms, 0x160);
            bms.WriteByte(0xA3); WriteU32(bms, resultAddr);
            body = bms.ToArray();
        }

        using var ms = new MemoryStream(96);
        ms.Write([0x56, 0x6A, 0x00, 0x8B, 0x0D]); WriteU32(ms, GWorld);
        ms.WriteByte(0xB8); WriteU32(ms, GetWorldInfoAddr);
        ms.Write([0xFF, 0xD0, 0x8B, 0xB0]); WriteU32(ms, unchecked((uint)gameOffset));
        ms.Write([0x85, 0xF6, 0x74, 0x06, 0x8B, 0xB6]); WriteU32(ms, unchecked((uint)onlineSubOffset));
        ms.Write([0xC7, 0x05]); WriteU32(ms, resultAddr); WriteU32(ms, 0);
        ms.Write([0x85, 0xF6, 0x74, checked((byte)body.Length)]);
        ms.Write(body);
        ms.Write([0x5E, 0xC3]);

        using (AcquireJobLock(DateTime.UtcNow + TimeSpan.FromSeconds(60)))
        {
            RunJob(ms.ToArray(), data);
            return _proc.ReadU32(resultAddr) != 0;
        }
    }

    public void Listen(int port)
    {
        uint b = BaseAddress;
        uint resultAddr = b + JobDataOffset;
        uint notifySlot = b + JobDataOffset + 0x08;
        uint errorAddr = b + JobDataOffset + 0x10;

        void Prepare()
        {
            _proc.Write(resultAddr, new byte[0x20]);
            _proc.Write(GetGEngine() + GEngineLastUrl + 0x18, PackU32((uint)port));
        }

        byte[] Ret(uint code)
        {
            byte[] r = new byte[12];
            r[0] = 0xC7;
            r[1] = 0x05;
            BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(2, 4), resultAddr);
            BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(6, 4), code);
            r[10] = 0x5E;
            r[11] = 0xC3;
            return r;
        }

        using var ms = new MemoryStream(192);
        ms.WriteByte(0x56); // push esi
        ms.Write([0x8B, 0x0D]); WriteU32(ms, GEngine);
        ms.Write([0x8B, 0x01, 0xFF, 0x90]); WriteU32(ms, GEngineCreateNetDriverSlot);
        ms.Write([0x85, 0xC0, 0x75, 0x0C]);
        ms.Write(Ret(2));
        ms.Write([0x8B, 0xF0]); // mov esi, eax
        ms.WriteByte(0x68); WriteU32(ms, errorAddr);
        ms.WriteByte(0xA1); WriteU32(ms, GEngine);
        ms.WriteByte(0x05); WriteU32(ms, GEngineLastUrl);
        ms.WriteByte(0x50);
        ms.WriteByte(0xA1); WriteU32(ms, GWorld);
        ms.Write([0x83, 0xC0, WorldNotify, 0x50]);
        ms.Write([0x8B, 0xCE, 0x8B, 0x06, 0xFF, 0x90]); WriteU32(ms, NetDriverInitListenSlot);
        ms.Write([0x85, 0xC0, 0x75, 0x0C]);
        ms.Write(Ret(3));
        ms.Write([0x8B, 0x0D]); WriteU32(ms, GWorld);
        ms.Write([0x89, 0xB1]); WriteU32(ms, WorldNetDriver);
        ms.Write([0x8D, 0x41, WorldNotify, 0x89, 0x46, NetDriverNotify]);
        ms.Write([0x6A, 0x00, 0x8B, 0x0D]); WriteU32(ms, GWorld);
        ms.WriteByte(0xB8); WriteU32(ms, GetWorldInfoAddr);
        ms.Write([0xFF, 0xD0, 0xC6, 0x80]); WriteU32(ms, 0x418); ms.WriteByte(NmDedicatedServer);
        // NetDriver->MasterMap->AddNetPackages()
        ms.Write([0x8B, 0x4E, NetDriverMasterMap, 0xB8]); WriteU32(ms, PackageMapAddNetPackages);
        ms.Write([0xFF, 0xD0]);
        // UPackage::NetObjectNotifies.AddItem(&NetDriver->ObjectNotify)
        ms.Write([0x8D, 0x46, NetDriverObjectNotify]);
        ms.WriteByte(0xA3); WriteU32(ms, notifySlot);
        ms.WriteByte(0x68); WriteU32(ms, notifySlot);
        ms.WriteByte(0xB9); WriteU32(ms, NetObjectNotifies);
        ms.WriteByte(0xB8); WriteU32(ms, TArrayPtrAddItem);
        ms.Write([0xFF, 0xD0]);
        ms.Write(Ret(1));

        using (AcquireJobLock(DateTime.UtcNow + TimeSpan.FromSeconds(60)))
        {
            RunJob(ms.ToArray(), prepare: Prepare);
            uint code = _proc.ReadU32(resultAddr);
            if (code != 1)
            {
                string err = _proc.ReadFString(errorAddr);
                throw new InvalidOperationException($"Listen on port {port} failed ({code}) {err}".Trim());
            }
        }
    }

    private IDisposable AcquireJobLock(DateTime deadline)
    {
        while (!Monitor.TryEnter(_jobLock, TimeSpan.FromMilliseconds(100)))
        {
            if (_isCancelled())
            {
                throw new JobCancelledException("Stopping.");
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new JobTimeoutException("Another job is still using the job block.");
            }
        }

        return new LockReleaser(_jobLock);
    }

    private static byte[] PackU32(uint value)
    {
        byte[] buf = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        return buf;
    }

    private static void WriteU32(Stream ms, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        ms.Write(buf);
    }

    private sealed class LockReleaser : IDisposable
    {
        private readonly object _gate;
        private bool _disposed;

        public LockReleaser(object gate) => _gate = gate;

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                Monitor.Exit(_gate);
            }
        }
    }
}
