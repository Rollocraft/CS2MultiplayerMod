using System.Globalization;
using System.Text;

namespace CS2MultiplayerMod.Core.Protocol
{
    /// <summary>
    /// Validation for everything a peer controls. Failures throw <see cref="ProtocolException"/>, which
    /// every receive path turns into a dropped message or disconnect.
    /// </summary>
    public static class WireGuard
    {
        /// <summary>Largest coordinate magnitude that can be meant seriously (CS2 maps are ~14 km).</summary>
        public const float MaxCoordinate = 1000000f;

        /// <summary>Cap for prefab/player names on the wire.</summary>
        public const int MaxNameLength = 128;

        /// <summary>Cap for one chat line.</summary>
        public const int MaxChatLength = 500;

        /// <summary>Cap for the reason a peer gives for asking to be re-synced (log text only).</summary>
        public const int MaxResyncReasonLength = 120;

        /// <summary>Cap for node/waypoint style repeat counts in commands.</summary>
        public const int MaxItemCount = 4096;

        /// <summary>
        /// A sanity bound, not a range: an extended curve parameter, clamped to 0..1 by every consumer.
        /// </summary>
        public const float MaxSplitPosition = 1000f;

        /// <summary>A bool byte that must be 0 or 1; anything else is "Invalid <paramref name="what"/>."</summary>
        public static bool ReadStrictBool(NetworkReader reader, string what)
        {
            byte value = reader.ReadByte();
            if (value > 1) throw new ProtocolException("Invalid " + what + ".");
            return value != 0;
        }

        /// <summary>
        /// A 16-bit count that is non-negative, under <paramref name="maxItems"/>, and fits the remaining bytes
        /// at <paramref name="bytesPerItem"/>, so a forged count cannot force a huge allocation.
        /// </summary>
        public static int ReadCount(NetworkReader reader, int bytesPerItem, int maxItems = MaxItemCount)
        {
            int count = reader.ReadShort();
            if (count < 0)
                throw new ProtocolException("Negative item count: " + count + ".");
            if (count > maxItems)
                throw new ProtocolException("Item count " + count + " exceeds limit " + maxItems + ".");
            if ((long)count * bytesPerItem > reader.Remaining)
                throw new ProtocolException("Item count " + count + " does not fit the remaining " +
                                            reader.Remaining + " payload byte(s).");
            return count;
        }

        /// <summary>Read a float that must be finite (no NaN/Infinity).</summary>
        public static float ReadFinite(NetworkReader reader)
        {
            float value = reader.ReadFloat();
            if (float.IsNaN(value) || float.IsInfinity(value))
                throw new ProtocolException("Non-finite float on the wire.");
            return value;
        }

        /// <summary>Read a world coordinate: finite and within plausible map bounds.</summary>
        public static float ReadCoordinate(NetworkReader reader)
        {
            float value = ReadFinite(reader);
            if (value < -MaxCoordinate || value > MaxCoordinate)
                throw new ProtocolException("Coordinate " + value + " outside plausible bounds.");
            return value;
        }

        /// <summary>Read a prefab-style name: required, sane length, no control characters.</summary>
        public static string ReadName(NetworkReader reader)
        {
            string value = reader.ReadString();
            if (string.IsNullOrEmpty(value))
                throw new ProtocolException("Empty name on the wire.");
            if (value.Length > MaxNameLength)
                throw new ProtocolException("Name longer than " + MaxNameLength + " characters.");
            for (int i = 0; i < value.Length; i++)
                if (char.IsControl(value[i]))
                    throw new ProtocolException("Control character in name.");
            return value;
        }

        /// <summary>Throw <see cref="ProtocolException"/> if <paramref name="value"/> is NaN or Infinity.</summary>
        public static void ValidateFinite(float value, string what = "float")
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
                throw new ProtocolException("Non-finite " + what + " on the wire.");
        }

        /// <summary>Throw <see cref="ProtocolException"/> if a coordinate is non-finite or outside map bounds.</summary>
        public static void ValidateCoordinate(float value)
        {
            ValidateFinite(value);
            if (value < -MaxCoordinate || value > MaxCoordinate)
                throw new ProtocolException("Coordinate " + value + " outside plausible bounds.");
        }

        /// <summary>Validate a prefab-style name: required, sane length, no control characters.</summary>
        public static void ValidateName(string value, string what = "name")
        {
            if (string.IsNullOrEmpty(value))
                throw new ProtocolException("Empty " + what + " on the wire.");
            if (value.Length > MaxNameLength)
                throw new ProtocolException(what + " longer than " + MaxNameLength + " characters.");
            for (int i = 0; i < value.Length; i++)
                if (char.IsControl(value[i]))
                    throw new ProtocolException("Control character in " + what + ".");
        }

        /// <summary>Throw <see cref="ProtocolException"/> if <paramref name="value"/> exceeds <paramref name="maxInclusive"/>.</summary>
        public static void ValidateByteRange(byte value, byte maxInclusive, string what)
        {
            if (value > maxInclusive)
                throw new ProtocolException("Invalid " + what + ": " + value + ".");
        }

        /// <summary>Validate and write an unsigned byte within <c>0..maxInclusive</c>.</summary>
        public static void WriteBoundedByte(NetworkWriter writer, byte value, byte maxInclusive, string what)
        {
            ValidateByteRange(value, maxInclusive, what);
            writer.WriteByte(value);
        }

        /// <summary>Read and validate an unsigned byte within <c>0..maxInclusive</c>.</summary>
        public static byte ReadBoundedByte(NetworkReader reader, byte maxInclusive, string what)
        {
            byte value = reader.ReadByte();
            ValidateByteRange(value, maxInclusive, what);
            return value;
        }

        /// <summary>Throw <see cref="ProtocolException"/> if unread trailing bytes remain in <paramref name="reader"/>.</summary>
        public static void RequireNoTrailingBytes(NetworkReader reader, string what)
        {
            if (reader.Remaining != 0)
                throw new ProtocolException("Trailing bytes in " + what + ": " + reader.Remaining + ".");
        }

        /// <summary>
        /// Strips control characters (log injection), truncates, never returns null. Sanitizes rather than
        /// rejects names and chat.
        /// </summary>
        public static string SanitizeText(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;

            var sb = new StringBuilder(value.Length < maxLength ? value.Length : maxLength);
            for (int i = 0; i < value.Length && sb.Length < maxLength; i++)
            {
                char c = value[i];
                if (char.IsControl(c)) continue;
                sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        /// <summary>
        /// <see cref="SanitizeText"/> for free text another player reads: also drops formatting characters
        /// (bidi overrides, zero-width marks), unpaired surrogates and stacked combining marks, and folds
        /// whitespace to single spaces. Never splits a surrogate pair at the cap.
        /// </summary>
        public static string SanitizeDisplayText(string value, int maxLength)
        {
            const int maxCombiningRun = 3;
            if (string.IsNullOrEmpty(value)) return string.Empty;

            var sb = new StringBuilder(value.Length < maxLength ? value.Length : maxLength);
            bool pendingSpace = false;
            int combiningRun = 0;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (char.IsWhiteSpace(c))
                {
                    pendingSpace = sb.Length > 0;
                    continue;
                }

                int width = 1;
                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1])) continue;
                    width = 2;
                    combiningRun = 0;
                }
                else
                {
                    UnicodeCategory category = char.GetUnicodeCategory(c);
                    if (category == UnicodeCategory.Control || category == UnicodeCategory.Format ||
                        category == UnicodeCategory.Surrogate || category == UnicodeCategory.OtherNotAssigned)
                        continue;
                    bool combining = category == UnicodeCategory.NonSpacingMark ||
                                     category == UnicodeCategory.EnclosingMark ||
                                     category == UnicodeCategory.SpacingCombiningMark;
                    combiningRun = combining ? combiningRun + 1 : 0;
                    if (combiningRun > maxCombiningRun) continue;
                }

                int space = pendingSpace ? 1 : 0;
                if (sb.Length + space + width > maxLength) break;
                if (space == 1) sb.Append(' ');
                pendingSpace = false;
                sb.Append(c);
                if (width == 2) sb.Append(value[++i]);
            }
            return sb.ToString();
        }

        /// <summary>Sanitize a player name; falls back to "Player" when nothing survives.</summary>
        public static string SanitizePlayerName(string value)
        {
            string clean = SanitizeText(value, 24);
            return clean.Length == 0 ? "Player" : clean;
        }
    }
}
