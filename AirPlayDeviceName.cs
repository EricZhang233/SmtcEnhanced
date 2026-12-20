// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Text;

internal static class AirPlayDeviceName
{
    // Only the root dictionary's name field is needed from the RTSP SETUP body.
    internal static string FromSetup(byte[] data, int start, int length)
    {
        if (start < 0 || length < 40 || length > 65536 || start > data.Length - length ||
            Encoding.ASCII.GetString(data, start, 8) != "bplist00") return "";

        int trailer = start + length - 32;
        int offsetSize = data[trailer + 6], referenceSize = data[trailer + 7];
        int objectCount, root, tableOffset;
        if (!ReadNumber(data, trailer + 8, 8, start + length, out objectCount) ||
            !ReadNumber(data, trailer + 16, 8, start + length, out root) ||
            !ReadNumber(data, trailer + 24, 8, start + length, out tableOffset) ||
            offsetSize < 1 || offsetSize > 8 || referenceSize < 1 || referenceSize > 8 ||
            tableOffset < 8 || tableOffset > trailer - start || objectCount > (trailer - start - tableOffset) / offsetSize)
            return "";

        int table = start + tableOffset;
        int dict = ObjectOffset(data, start, table, offsetSize, objectCount, root);
        int entries;
        if (dict < 0 || (data[dict] >> 4) != 0xd || !ReadLength(data, ref dict, table, out entries) ||
            entries > (table - dict) / (2 * referenceSize)) return "";

        for (int i = 0; i < entries; i++) {
            int key, value;
            if (!ReadNumber(data, dict + i * referenceSize, referenceSize, table, out key) ||
                ReadString(data, ObjectOffset(data, start, table, offsetSize, objectCount, key), table) != "name") continue;
            if (ReadNumber(data, dict + (entries + i) * referenceSize, referenceSize, table, out value))
                return ReadString(data, ObjectOffset(data, start, table, offsetSize, objectCount, value), table).Trim();
            return "";
        }
        return "";
    }

    private static int ObjectOffset(byte[] data, int start, int table, int width, int count, int index)
    {
        int relative;
        if (index >= count || !ReadNumber(data, table + index * width, width, data.Length, out relative) ||
            relative < 8 || relative >= table - start) return -1;
        return start + relative;
    }

    private static string ReadString(byte[] data, int position, int limit)
    {
        if (position < 0 || position >= limit) return "";
        int type = data[position] >> 4;
        if (type != 5 && type != 6) return "";
        int count;
        int width = type == 6 ? 2 : 1;
        if (!ReadLength(data, ref position, limit, out count) || count > 255 || count > (limit - position) / width)
            return "";
        return (type == 6 ? Encoding.BigEndianUnicode : Encoding.ASCII).GetString(data, position, count * width);
    }

    private static bool ReadLength(byte[] data, ref int position, int limit, out int count)
    {
        count = data[position++] & 0xf;
        if (count != 15) return true;
        if (position >= limit || (data[position] >> 4) != 1 || (data[position] & 0xf) > 3) return false;
        int width = 1 << (data[position++] & 0xf);
        bool valid = ReadNumber(data, position, width, limit, out count);
        position += width;
        return valid;
    }

    private static bool ReadNumber(byte[] data, int position, int width, int limit, out int number)
    {
        number = 0;
        if (position < 0 || width < 1 || width > 8 || position > limit - width) return false;
        ulong value = 0;
        for (int i = 0; i < width; i++) value = (value << 8) | data[position + i];
        if (value > int.MaxValue) return false;
        number = (int)value;
        return true;
    }
}
