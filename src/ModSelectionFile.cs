using System.IO;
using System.Text;

namespace RuinaProfiles;

// The game's ModSetting.save is an NRBF stream with a fixed Sd.Di / Sd.Kv[] schema.
// Model just these records. Reading a save never constructs types named by an input file.
internal static class ModSelectionFile
{
    private static readonly byte[] Header = WriteHeader();
    private const int MaximumItems = 100_000;

    internal static byte[] Encode(IEnumerable<string> order, IEnumerable<string> enabled)
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output, Encoding.UTF8, true);
        writer.Write(Header);
        int nextId = 10;
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        WriteArray(7, order.ToArray());
        WriteArray(9, enabled.ToArray());
        writer.Write((byte)11); // MessageEnd
        return output.ToArray();

        void WriteArray(int id, string[] values)
        {
            writer.Write((byte)16); // ArraySingleObject
            writer.Write(id);
            writer.Write(values.Length);
            foreach (string value in values)
            {
                if (ids.TryGetValue(value, out int existing)) WriteReference(writer, existing);
                else
                {
                    ids.Add(value, nextId);
                    WriteString(writer, nextId++, value);
                }
            }
        }
    }

    internal static (string[] Order, string[] Enabled) Read(string file)
    {
        if (!File.Exists(file)) return ([], []);
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (input.Length > 16 * 1024 * 1024) return ([], []);
        using var reader = new BinaryReader(input, Encoding.UTF8);
        if (!reader.ReadBytes(Header.Length).AsSpan().SequenceEqual(Header)) return ([], []);
        try
        {
            var strings = new Dictionary<int, string>();
            string[] order = ReadArray(7, reader, strings);
            string[] enabled = ReadArray(9, reader, strings);
            return reader.ReadByte() == 11 ? (order, enabled) : ([], []);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or ArgumentException)
        {
            return ([], []);
        }
    }

    private static string[] ReadArray(int id, BinaryReader reader, Dictionary<int, string> strings)
    {
        if (reader.ReadByte() != 16 || reader.ReadInt32() != id) throw new InvalidDataException();
        int count = reader.ReadInt32();
        if (count < 0 || count > MaximumItems) throw new InvalidDataException();
        var values = new string[count];
        for (int i = 0; i < values.Length; i++)
        {
            byte kind = reader.ReadByte();
            int objectId = reader.ReadInt32();
            if (kind == 6)
            {
                values[i] = reader.ReadString();
                strings.Add(objectId, values[i]);
            }
            else if (kind == 9 && strings.TryGetValue(objectId, out var text)) values[i] = text;
            else throw new InvalidDataException();
        }
        return values;
    }

    private static byte[] WriteHeader()
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write((byte)0); // SerializedStreamHeader
        w.Write(1); w.Write(-1); w.Write(1); w.Write(0);
        w.Write((byte)12); w.Write(2); // BinaryLibrary
        w.Write("Assembly-CSharp, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null");
        w.Write((byte)5); w.Write(1); w.Write("Sd.Di"); w.Write(1); w.Write("li");
        w.Write((byte)4); w.Write("Sd.Kv[]"); w.Write(2); w.Write(2);
        WriteReference(w, 3);
        w.Write((byte)7); w.Write(3); w.Write((byte)0); w.Write(1); w.Write(2); // Sd.Kv[2]
        w.Write((byte)4); w.Write("Sd.Kv"); w.Write(2);
        WriteReference(w, 4); WriteReference(w, 5);
        w.Write((byte)5); w.Write(4); w.Write("Sd.Kv"); w.Write(2); w.Write("k"); w.Write("b");
        w.Write((byte)1); w.Write((byte)2); w.Write(2);
        WriteString(w, 6, "orders"); WriteReference(w, 7);
        w.Write((byte)1); w.Write(5); w.Write(4); // ClassWithId reuses the Sd.Kv schema
        WriteString(w, 8, "lastActivated"); WriteReference(w, 9);
        return stream.ToArray();
    }

    private static void WriteString(BinaryWriter writer, int id, string value)
    {
        writer.Write((byte)6); writer.Write(id); writer.Write(value);
    }

    private static void WriteReference(BinaryWriter writer, int id)
    {
        writer.Write((byte)9); writer.Write(id);
    }
}
