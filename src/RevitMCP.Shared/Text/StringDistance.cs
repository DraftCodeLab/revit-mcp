using System;

namespace RevitMCP.Shared.Text
{
    public static class StringDistance
    {
        public static int Levenshtein(string a, string b)
        {
            if (string.IsNullOrEmpty(a)) return b?.Length ?? 0;
            if (string.IsNullOrEmpty(b)) return a.Length;

            int m = a.Length;
            int n = b.Length;
            int[] prev = new int[n + 1];
            int[] curr = new int[n + 1];
            for (int j = 0; j <= n; j++) prev[j] = j;

            for (int i = 1; i <= m; i++)
            {
                curr[0] = i;
                for (int j = 1; j <= n; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    int del = prev[j] + 1;
                    int ins = curr[j - 1] + 1;
                    int sub = prev[j - 1] + cost;
                    int best = del < ins ? del : ins;
                    curr[j] = best < sub ? best : sub;
                }
                int[] swap = prev;
                prev = curr;
                curr = swap;
            }

            return prev[n];
        }
    }
}
