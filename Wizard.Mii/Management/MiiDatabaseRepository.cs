using WheelWizard.Shared.Binary;
using WheelWizard.Shared.MessageTranslations;

namespace WheelWizard.WiiManagement.MiiManagement;

/// <summary>Reads and edits RFL_DB.dat. Hosts decide which database to open.</summary>
public abstract class MiiDatabaseRepository : IMiiRepositoryService
{
    private const int MiiLength = MiiSerializer.MiiBlockSize;
    private const int IdOffset = 0x18;
    private const int MaxMiiSlots = 100;
    private const int CrcOffset = 0x1F1DE;
    private const int HeaderOffset = 0x04;
    private static readonly byte[] EmptyMii = Enumerable.Repeat((byte)0x00, MiiLength).ToArray();

    /// <summary>Called once per operation, so reads and writes always go to the same database.</summary>
    protected abstract IMiiDatabaseFile OpenDatabase();

    public List<byte[]> LoadAllBlocks() => ReadBlocks(ReadDatabase(OpenDatabase()));

    private static List<byte[]> ReadBlocks(byte[] db)
    {
        var result = new List<byte[]>();
        for (var offset = HeaderOffset; offset + MiiLength <= db.Length && result.Count < MaxMiiSlots; offset += MiiLength)
            result.Add(db.AsSpan(offset, MiiLength).ToArray());
        return result;
    }

    public OperationResult SaveAllBlocks(List<byte[]> blocks)
    {
        if (blocks.Count > MaxMiiSlots || blocks.Any(block => block is not { Length: MiiLength }))
            return Fail("Invalid Mii blocks.", MessageTranslation.Error_UpdateMiiDb_BlockSizeInvalid);

        return EditBlocks(current =>
        {
            current.Clear();
            current.AddRange(blocks);
            return Ok();
        });
    }

    private OperationResult WithWriteLock(Func<IMiiDatabaseFile, OperationResult> write)
    {
        var database = OpenDatabase();
        var handle = TryCatch(database.AcquireWriteLock, "Cannot lock the Mii database. Check permissions or try again.");
        if (handle.IsFailure)
            return handle;
        using (handle.Value)
            return write(database);
    }

    private OperationResult EditBlocks(Func<List<byte[]>, OperationResult> edit) =>
        WithWriteLock(database => EditBlocks(database, edit));

    private static OperationResult EditBlocks(IMiiDatabaseFile database, Func<List<byte[]>, OperationResult> edit)
    {
        if (!database.Exists())
            return Fail("RFL_DB.dat not found.", MessageTranslation.Error_UpdateMiiDb_RFLdbNotFound);

        var db = ReadDatabase(database);
        if (db.Length < CrcOffset + 2)
            return Fail("RFL_DB.dat is incomplete or could not be read.");

        var existingCrc = BigEndianBinary.BufferToUint16(db, CrcOffset);
        var calcCrc = Crc.ComputeCrc16Ccitt(db, 0, CrcOffset);
        if (existingCrc != calcCrc)
            return Fail(
                $"Corrupt Mii database (bad CRC 0x{existingCrc:X4}, expected 0x{calcCrc:X4}).",
                MessageTranslation.Error_UpdateMiiDb_CorruptDb,
                null,
                new { actualCrc = $"{existingCrc:X4}", expectedCrc = $"{calcCrc:X4}" }
            );

        var blocks = ReadBlocks(db);
        var result = edit(blocks);
        if (result.IsFailure)
            return result;

        using var ms = new MemoryStream(db);
        ms.Seek(HeaderOffset, SeekOrigin.Begin);

        for (var i = 0; i < MaxMiiSlots; i++)
        {
            var block = i < blocks.Count ? blocks[i] : EmptyMii;
            ms.Write(block, 0, MiiLength);
        }

        var crc = Crc.ComputeCrc16Ccitt(db, 0, CrcOffset);
        db[CrcOffset] = (byte)(crc >> 8);
        db[CrcOffset + 1] = (byte)(crc & 0xFF);

        return database.WriteAllBytes(db, "Failed to save RFL_DB.dat.");
    }

    public byte[]? GetRawBlockByAvatarId(uint clientId)
    {
        if (clientId == 0)
            return null;

        return LoadAllBlocks().Find(block => BigEndianBinary.BufferToUint32(block, IdOffset) == clientId);
    }

    public bool Exists()
    {
        var database = OpenDatabase();
        return database.Exists();
    }

    public OperationResult ForceCreateDatabase() => WithWriteLock(CreateDatabase);

    private static OperationResult CreateDatabase(IMiiDatabaseFile database)
    {
        if (database.Exists())
            return Fail("Database already exists.", MessageTranslation.Error_MiiDBAlreadyExists);

        var db = new byte[779_968];
        // first 4 bytes should be the RNOD magic "RNOD"
        db[0] = 0x52;
        db[1] = 0x4E;
        db[2] = 0x4F;
        db[3] = 0x44;

        db[0x1CE0 + 0x0C] = 0x80;
        //and at offset 0x01d00 we have the RNHD magic "RNHD"
        db[0x1D00] = 0x52;
        db[0x1D01] = 0x4E;
        db[0x1D02] = 0x48;
        db[0x1D03] = 0x44;

        db[0x1D04] = 0xFF;
        db[0x1D05] = 0xFF;
        db[0x1D06] = 0xFF;
        db[0x1D07] = 0xFF;

        var crc = Crc.ComputeCrc16Ccitt(db, 0, CrcOffset);
        db[CrcOffset] = (byte)(crc >> 8);
        db[CrcOffset + 1] = (byte)(crc & 0xFF);

        return database.WriteAllBytes(db, "Failed to create RFL_DB.dat.");
    }

    public OperationResult UpdateBlockByClientId(uint clientId, byte[] newBlock)
    {
        if (clientId == 0)
            return Fail("Invalid Client ID.", MessageTranslation.Error_UpdateMiiDb_InvalidClId);
        if (newBlock.Length != MiiLength)
            return Fail("Mii block size invalid.", MessageTranslation.Error_UpdateMiiDb_BlockSizeInvalid);
        return EditBlocks(blocks =>
        {
            var index = blocks.FindIndex(block => BigEndianBinary.BufferToUint32(block, IdOffset) == clientId);
            if (index < 0)
                return Fail("Mii not found.", MessageTranslation.Error_UpdateMiiDb_MiiNotFound);
            blocks[index] = newBlock;
            return Ok();
        });
    }

    public bool? HasValidChecksum()
    {
        var db = ReadDatabase(OpenDatabase());
        if (db.Length < CrcOffset + 2)
            return null;
        var stored = (ushort)((db[CrcOffset] << 8) | db[CrcOffset + 1]);
        return stored == Crc.ComputeCrc16Ccitt(db, 0, CrcOffset);
    }

    private static byte[] ReadDatabase(IMiiDatabaseFile database)
    {
        try
        {
            return database.Exists() ? database.ReadAllBytes() : [];
        }
        catch
        {
            return [];
        }
    }

    public OperationResult AddMiiToBlocks(byte[]? rawMiiData)
    {
        if (rawMiiData is not { Length: MiiLength })
            return Fail("Invalid Mii block size.");

        return EditBlocks(blocks =>
        {
            var index = blocks.FindIndex(block => block.SequenceEqual(EmptyMii));
            if (index < 0)
                return Fail("No empty Mii slot available.");

            // two launchers can propose the same timestamp. advance only the 29 counter bits.
            var id = BigEndianBinary.BufferToUint32(rawMiiData, IdOffset);
            var taken = blocks.Select(block => BigEndianBinary.BufferToUint32(block, IdOffset)).ToHashSet();
            while (taken.Contains(id))
                id = (id & 0xE0000000u) | ((id + 1) & 0x1FFFFFFFu);
            BigEndianBinary.WriteUInt32BigEndian(rawMiiData, IdOffset, id);
            blocks[index] = rawMiiData;
            return Ok();
        });
    }
}
