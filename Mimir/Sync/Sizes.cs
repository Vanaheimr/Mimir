/*
 * Copyright (c) 2010-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of Vanaheimr Mimir <https://www.github.com/Vanaheimr/Mimir>
 *
 * Licensed under the Affero GPL license, Version 3.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.gnu.org/licenses/agpl.html
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

#region Usings

using System.Globalization;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// Numbers of bytes as people write them: "10G", "1.5 GiB", "500M".
    /// </summary>
    /// <remarks>
    /// Always in powers of 1024: a quota of "10G" is 10 GiB, the way the disk
    /// tools of the operating systems count, and the way a person setting
    /// one means it.
    /// </remarks>
    public static class Sizes
    {

        private static readonly String[] units = [ "bytes", "KiB", "MiB", "GiB", "TiB", "PiB" ];

        #region Format(Bytes)

        /// <summary>
        /// "0 bytes", "512 bytes", "1.5 KiB", "10 GiB".
        /// </summary>
        public static String Format(Int64 Bytes)
        {

            if (Bytes < 1024)
                return Bytes == 1 ? "1 byte" : $"{Bytes} bytes";

            var value  = (Double) Bytes;
            var unit   = 0;

            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }

            return $"{value.ToString(value < 10 ? "0.#" : "0", CultureInfo.InvariantCulture)} {units[unit]}";

        }

        #endregion

        #region TryParse(Text, out Bytes)

        /// <summary>
        /// A number of bytes, with K, M, G, T or P - "KiB", "KB" and "k" alike -
        /// and a fraction where one helps: "1.5G".
        /// </summary>
        public static Boolean TryParse(String?    Text,
                                       out Int64  Bytes)
        {

            Bytes = 0;

            if (String.IsNullOrWhiteSpace(Text))
                return false;

            var text  = Text.Trim().Replace(" ", "");
            var end   = 0;

            while (end < text.Length && (Char.IsAsciiDigit(text[end]) || text[end] == '.'))
                end++;

            if (end == 0 ||
                !Decimal.TryParse(text[..end], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
                return false;

            var power = text[end..].ToUpperInvariant() switch {
                            "" or "B" or "BYTES" or "BYTE"  => 0,
                            "K" or "KB" or "KIB"            => 1,
                            "M" or "MB" or "MIB"            => 2,
                            "G" or "GB" or "GIB"            => 3,
                            "T" or "TB" or "TIB"            => 4,
                            "P" or "PB" or "PIB"            => 5,
                            _                               => -1
                        };

            if (power < 0)
                return false;

            try
            {

                var bytes = number;

                for (var i = 0; i < power; i++)
                    bytes *= 1024;

                Bytes = (Int64) Decimal.Round(bytes, MidpointRounding.AwayFromZero);

                return true;

            }
            catch (OverflowException)
            {
                return false;
            }

        }

        #endregion

    }

}
