using System.Collections.Generic;

namespace RevitMCP.App.Services
{
    public sealed class NaturalStringComparer : IComparer<string>
    {
        public static readonly NaturalStringComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x == null) return -1;
            if (y == null) return 1;

            int ix = 0, iy = 0;
            while (ix < x.Length && iy < y.Length)
            {
                if (char.IsDigit(x[ix]) && char.IsDigit(y[iy]))
                {
                    int sx = ix;
                    while (ix < x.Length && char.IsDigit(x[ix])) ix++;
                    int sy = iy;
                    while (iy < y.Length && char.IsDigit(y[iy])) iy++;

                    string nx = x.Substring(sx, ix - sx).TrimStart('0');
                    string ny = y.Substring(sy, iy - sy).TrimStart('0');
                    int cmp = nx.Length.CompareTo(ny.Length);
                    if (cmp == 0) cmp = string.CompareOrdinal(nx, ny);
                    if (cmp != 0) return cmp;
                }
                else
                {
                    char cx = char.ToUpperInvariant(x[ix]);
                    char cy = char.ToUpperInvariant(y[iy]);
                    int cmp = cx.CompareTo(cy);
                    if (cmp != 0) return cmp;
                    ix++;
                    iy++;
                }
            }

            return x.Length.CompareTo(y.Length);
        }
    }
}
