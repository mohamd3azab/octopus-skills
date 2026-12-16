#if NETFRAMEWORK
// Revit 2023 and 2024 run .NET Framework 4.8 (docs/REVIT_VERSIONS.md). These add the .NET 8 members Octopus uses, with
// the same names and behaviour, so the shared code compiles unchanged. C# 14 extension blocks add static members
// (Math.Clamp, Convert.ToHexString) as well as instance ones. Compiled only for the 2023 and 2024 builds.
global using RevitProjectBrain.Compat; // every namespace, Outset's Exporter included
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace RevitProjectBrain.Compat;

internal static class FrameworkStatics
{
    extension(Math)
    {
        public static double Clamp(double value, double min, double max) => value < min ? min : value > max ? max : value;
        public static int Clamp(int value, int min, int max) => value < min ? min : value > max ? max : value;
        public static long Clamp(long value, long min, long max) => value < min ? min : value > max ? max : value;
    }

    extension(double)
    {
        public static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
    }

    extension(float)
    {
        public static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }

    extension(char)
    {
        public static bool IsAsciiDigit(char c) => c is >= '0' and <= '9';
        public static bool IsAsciiLetter(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
        public static bool IsAsciiLetterOrDigit(char c) => char.IsAsciiLetter(c) || char.IsAsciiDigit(c);
        public static bool IsAsciiHexDigit(char c) => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f' or >= 'A' and <= 'F';
    }

    extension(string)
    {
        public static string Join(char separator, params string?[] values) => string.Join(separator.ToString(), values);
        public static string Join(char separator, params object?[] values) => string.Join(separator.ToString(), values);
        public static string Join<T>(char separator, IEnumerable<T> values) => string.Join(separator.ToString(), values);
    }

    extension(Convert)
    {
        public static string ToHexString(byte[] bytes)
        {
            var text = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) text.Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            return text.ToString();
        }

        public static byte[] FromHexString(string text)
        {
            if (text.Length % 2 != 0) throw new FormatException("A hex string needs an even number of characters.");
            var bytes = new byte[text.Length / 2];
            for (var i = 0; i < bytes.Length; i++) bytes[i] = byte.Parse(text.Substring(i * 2, 2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
            return bytes;
        }
    }

    extension(SHA256)
    {
        public static byte[] HashData(byte[] source) { using var sha = SHA256.Create(); return sha.ComputeHash(source); }
        public static byte[] HashData(Stream source) { using var sha = SHA256.Create(); return sha.ComputeHash(source); }
    }

    extension(RandomNumberGenerator)
    {
        public static byte[] GetBytes(int count)
        {
            var bytes = new byte[count];
            using var random = RandomNumberGenerator.Create();
            random.GetBytes(bytes);
            return bytes;
        }

        public static int GetInt32(int toExclusive) => RandomNumberGenerator.GetInt32(0, toExclusive);

        public static int GetInt32(int fromInclusive, int toExclusive)
        {
            if (fromInclusive >= toExclusive) throw new ArgumentOutOfRangeException(nameof(toExclusive));
            var range = (uint)(toExclusive - fromInclusive);
            var limit = uint.MaxValue - uint.MaxValue % range; // reject the uneven tail, so every value is equally likely
            uint value;
            do value = BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4), 0); while (value >= limit);
            return (int)(fromInclusive + value % range);
        }
    }

    extension(Rfc2898DeriveBytes)
    {
        public static byte[] Pbkdf2(string password, byte[] salt, int iterations, HashAlgorithmName hashAlgorithm, int outputLength)
        {
            using var derive = new Rfc2898DeriveBytes(password, salt, iterations, hashAlgorithm);
            return derive.GetBytes(outputLength);
        }
    }

    extension(Path)
    {
        public static bool IsPathFullyQualified(string path) =>
            path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/'
            || path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal);

        public static bool EndsInDirectorySeparator(string? path) =>
            !string.IsNullOrEmpty(path) && path![path.Length - 1] is '\\' or '/';

        public static string TrimEndingDirectorySeparator(string path) =>
            Path.EndsInDirectorySeparator(path) && path.Length > Path.GetPathRoot(path)!.Length ? path.Substring(0, path.Length - 1) : path;

        public static string GetRelativePath(string relativeTo, string path)
        {
            var from = Path.GetFullPath(relativeTo);
            var to = Path.GetFullPath(path);
            if (!string.Equals(Path.GetPathRoot(from), Path.GetPathRoot(to), StringComparison.OrdinalIgnoreCase)) return to;
            var fromParts = from.TrimEnd('\\', '/').Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            var toParts = to.TrimEnd('\\', '/').Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            var same = 0;
            while (same < fromParts.Length && same < toParts.Length && string.Equals(fromParts[same], toParts[same], StringComparison.OrdinalIgnoreCase)) same++;
            var parts = Enumerable.Repeat("..", fromParts.Length - same).Concat(toParts.Skip(same)).ToArray();
            return parts.Length == 0 ? "." : string.Join("\\", parts);
        }

        public static string Join(string? a, string? b) =>
            string.IsNullOrEmpty(a) ? b ?? "" : string.IsNullOrEmpty(b) ? a! : a + (Path.EndsInDirectorySeparator(a) || b![0] is '\\' or '/' ? "" : "\\") + b;
    }

    extension(File)
    {
        public static void Move(string source, string destination, bool overwrite)
        {
            if (overwrite && File.Exists(destination))
            {
                // Replace keeps the move as close to one step as .NET Framework allows on the same volume.
                try { File.Replace(source, destination, null, ignoreMetadataErrors: true); return; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { File.Delete(destination); }
            }
            File.Move(source, destination);
        }

        public static Task<string> ReadAllTextAsync(string path, CancellationToken cancellation = default) =>
            Task.Run(() => File.ReadAllText(path), cancellation);

        public static Task<string> ReadAllTextAsync(string path, Encoding encoding, CancellationToken cancellation = default) =>
            Task.Run(() => File.ReadAllText(path, encoding), cancellation);

        public static Task WriteAllTextAsync(string path, string? contents, CancellationToken cancellation = default) =>
            Task.Run(() => File.WriteAllText(path, contents), cancellation);

        public static Task WriteAllTextAsync(string path, string? contents, Encoding encoding, CancellationToken cancellation = default) =>
            Task.Run(() => File.WriteAllText(path, contents, encoding), cancellation);

        public static Task<byte[]> ReadAllBytesAsync(string path, CancellationToken cancellation = default) =>
            Task.Run(() => File.ReadAllBytes(path), cancellation);

        public static Task WriteAllBytesAsync(string path, byte[] bytes, CancellationToken cancellation = default) =>
            Task.Run(() => File.WriteAllBytes(path, bytes), cancellation);
    }

    extension(Environment)
    {
        public static int ProcessId { get { using var self = Process.GetCurrentProcess(); return self.Id; } }
        public static string? ProcessPath { get { using var self = Process.GetCurrentProcess(); return self.MainModule?.FileName; } }
    }

    extension(OperatingSystem)
    {
        public static bool IsWindows() => Environment.OSVersion.Platform == PlatformID.Win32NT;
    }

    extension(ArgumentNullException)
    {
        public static void ThrowIfNull(object? argument, string? paramName = null)
        {
            if (argument is null) throw new ArgumentNullException(paramName);
        }
    }

    extension(ArgumentException)
    {
        public static void ThrowIfNullOrEmpty(string? argument, string? paramName = null)
        {
            if (string.IsNullOrEmpty(argument)) throw new ArgumentException("The value cannot be empty.", paramName);
        }

        public static void ThrowIfNullOrWhiteSpace(string? argument, string? paramName = null)
        {
            if (string.IsNullOrWhiteSpace(argument)) throw new ArgumentException("The value cannot be empty.", paramName);
        }
    }

    extension(Stopwatch)
    {
        public static TimeSpan GetElapsedTime(long startingTimestamp) => Stopwatch.GetElapsedTime(startingTimestamp, Stopwatch.GetTimestamp());
        public static TimeSpan GetElapsedTime(long startingTimestamp, long endingTimestamp) =>
            TimeSpan.FromTicks((long)((endingTimestamp - startingTimestamp) * ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency)));
    }

    extension(Enum)
    {
        public static TEnum[] GetValues<TEnum>() where TEnum : struct, Enum => (TEnum[])Enum.GetValues(typeof(TEnum));
        public static string[] GetNames<TEnum>() where TEnum : struct, Enum => Enum.GetNames(typeof(TEnum));
        public static bool IsDefined<TEnum>(TEnum value) where TEnum : struct, Enum => Enum.IsDefined(typeof(TEnum), value);
        public static TEnum Parse<TEnum>(string value) where TEnum : struct, Enum => (TEnum)Enum.Parse(typeof(TEnum), value);
        public static TEnum Parse<TEnum>(string value, bool ignoreCase) where TEnum : struct, Enum => (TEnum)Enum.Parse(typeof(TEnum), value, ignoreCase);
    }

    extension(Array)
    {
        public static void Clear(Array array) => Array.Clear(array, 0, array.Length);
        public static void Fill<T>(T[] array, T value) { for (var i = 0; i < array.Length; i++) array[i] = value; }
    }

    extension(StringSplitOptions)
    {
        /// <summary>.NET 8's TrimEntries flag; the Split members below honour it. .NET Framework's own Split rejects it.</summary>
        public static StringSplitOptions TrimEntries => (StringSplitOptions)2;
    }

    extension(HttpStatusCode)
    {
        public static HttpStatusCode TooManyRequests => (HttpStatusCode)429;
    }
}

/// <summary>Classic extension methods, public so that agents' scripts in Revit 2023 and 2024 can use the same .NET 8 calls
/// (AiScripts adds this namespace to their usings there). C# 14 extension blocks stay in the internal classes.</summary>
public static class FrameworkMembers
{
    // ---- string ----
    public static bool Contains(this string text, string value, StringComparison comparison) => text.IndexOf(value, comparison) >= 0;
    public static bool Contains(this string text, char value) => text.IndexOf(value) >= 0;
    public static bool Contains(this string text, char value, StringComparison comparison) => text.IndexOf(value.ToString(), comparison) >= 0;
    public static bool StartsWith(this string text, char value) => text.Length > 0 && text[0] == value;
    public static bool EndsWith(this string text, char value) => text.Length > 0 && text[text.Length - 1] == value;
    public static int IndexOf(this string text, char value, StringComparison comparison) => text.IndexOf(value.ToString(), comparison);

    public static string Replace(this string text, string oldValue, string? newValue, StringComparison comparison)
    {
        if (string.IsNullOrEmpty(oldValue)) throw new ArgumentException("The value to replace cannot be empty.", nameof(oldValue));
        var result = new StringBuilder();
        var start = 0;
        for (var at = text.IndexOf(oldValue, comparison); at >= 0; at = text.IndexOf(oldValue, start, comparison))
        {
            result.Append(text, start, at - start).Append(newValue);
            start = at + oldValue.Length;
        }
        return start == 0 ? text : result.Append(text, start, text.Length - start).ToString();
    }

    public static string[] Split(this string text, char separator, StringSplitOptions options = StringSplitOptions.None) =>
        Split(text, separator.ToString(), int.MaxValue, options);
    public static string[] Split(this string text, char separator, int count, StringSplitOptions options = StringSplitOptions.None) =>
        Split(text, separator.ToString(), count, options);
    public static string[] Split(this string text, string? separator, StringSplitOptions options = StringSplitOptions.None) =>
        Split(text, separator, int.MaxValue, options);

    public static string[] Split(this string text, string? separator, int count, StringSplitOptions options)
    {
        var trim = ((int)options & 2) != 0;
        var removeEmpty = (options & StringSplitOptions.RemoveEmptyEntries) != 0;
        if (count <= 0) return [];
        var parts = string.IsNullOrEmpty(separator) ? [text] : text.Split([separator!], StringSplitOptions.None);
        var result = new List<string>();
        for (var i = 0; i < parts.Length; i++)
        {
            if (result.Count == count - 1)
            {
                // The last allowed entry keeps the rest of the text, separators included, as .NET 8 does.
                var rest = string.Join(separator ?? "", parts, i, parts.Length - i);
                rest = trim ? rest.Trim() : rest;
                if (!(removeEmpty && rest.Length == 0)) result.Add(rest);
                break;
            }
            var part = trim ? parts[i].Trim() : parts[i];
            if (removeEmpty && part.Length == 0) continue;
            result.Add(part);
        }
        return result.ToArray();
    }

    public static IEnumerable<TResult> Select<TResult>(this System.Text.RegularExpressions.MatchCollection matches, Func<System.Text.RegularExpressions.Match, TResult> selector) =>
        matches.Cast<System.Text.RegularExpressions.Match>().Select(selector);

    // ---- spans ----
    public static int IndexOfAny(this ReadOnlySpan<char> span, string values) => span.IndexOfAny(values.AsSpan());
    public static bool StartsWith(this ReadOnlySpan<char> span, string value) => span.StartsWith(value.AsSpan());
    public static bool EndsWith(this ReadOnlySpan<char> span, string value) => span.EndsWith(value.AsSpan());
    public static bool SequenceEqual(this ReadOnlySpan<char> span, string value) => span.SequenceEqual(value.AsSpan());

    // ---- dictionaries and collections ----
    public static TValue? GetValueOrDefault<TKey, TValue>(this Dictionary<TKey, TValue> dictionary, TKey key) where TKey : notnull =>
        dictionary.TryGetValue(key, out var value) ? value : default;
    public static TValue GetValueOrDefault<TKey, TValue>(this Dictionary<TKey, TValue> dictionary, TKey key, TValue defaultValue) where TKey : notnull =>
        dictionary.TryGetValue(key, out var value) ? value : defaultValue;
    public static TValue? GetValueOrDefault<TKey, TValue>(this IReadOnlyDictionary<TKey, TValue> dictionary, TKey key) =>
        dictionary.TryGetValue(key, out var value) ? value : default;
    public static TValue GetValueOrDefault<TKey, TValue>(this IReadOnlyDictionary<TKey, TValue> dictionary, TKey key, TValue defaultValue) =>
        dictionary.TryGetValue(key, out var value) ? value : defaultValue;
    public static TValue? GetValueOrDefault<TKey, TValue>(this ConcurrentDictionary<TKey, TValue> dictionary, TKey key) where TKey : notnull =>
        dictionary.TryGetValue(key, out var value) ? value : default;
    public static TValue GetValueOrDefault<TKey, TValue>(this ConcurrentDictionary<TKey, TValue> dictionary, TKey key, TValue defaultValue) where TKey : notnull =>
        dictionary.TryGetValue(key, out var value) ? value : defaultValue;
    public static TValue? GetValueOrDefault<TKey, TValue>(this SortedDictionary<TKey, TValue> dictionary, TKey key) where TKey : notnull =>
        dictionary.TryGetValue(key, out var value) ? value : default;

    public static bool TryAdd<TKey, TValue>(this Dictionary<TKey, TValue> dictionary, TKey key, TValue value) where TKey : notnull
    {
        if (dictionary.ContainsKey(key)) return false;
        dictionary.Add(key, value);
        return true;
    }

    public static bool Remove<TKey, TValue>(this Dictionary<TKey, TValue> dictionary, TKey key, out TValue value) where TKey : notnull
    {
        if (!dictionary.TryGetValue(key, out value!)) return false;
        dictionary.Remove(key);
        return true;
    }

    public static bool TryAdd(this JsonObject json, string name, JsonNode? value)
    {
        if (json.ContainsKey(name)) return false;
        json.Add(name, value);
        return true;
    }

    public static void Deconstruct<TKey, TValue>(this KeyValuePair<TKey, TValue> pair, out TKey key, out TValue value)
    {
        key = pair.Key;
        value = pair.Value;
    }

    public static bool TryDequeue<T>(this Queue<T> queue, out T result)
    {
        if (queue.Count == 0) { result = default!; return false; }
        result = queue.Dequeue();
        return true;
    }

    public static bool TryPeek<T>(this Queue<T> queue, out T result)
    {
        if (queue.Count == 0) { result = default!; return false; }
        result = queue.Peek();
        return true;
    }

    public static bool TryPop<T>(this Stack<T> stack, out T result)
    {
        if (stack.Count == 0) { result = default!; return false; }
        result = stack.Pop();
        return true;
    }

    public static bool TryPeek<T>(this Stack<T> stack, out T result)
    {
        if (stack.Count == 0) { result = default!; return false; }
        result = stack.Peek();
        return true;
    }

    // ---- LINQ added after .NET Framework ----
    public static IEnumerable<T> DistinctBy<T, TKey>(this IEnumerable<T> source, Func<T, TKey> key, IEqualityComparer<TKey>? comparer = null)
    {
        var seen = new HashSet<TKey>(comparer);
        foreach (var item in source) if (seen.Add(key(item))) yield return item;
    }

    public static T? MaxBy<T, TKey>(this IEnumerable<T> source, Func<T, TKey> key, IComparer<TKey>? comparer = null) => Best(source, key, comparer, 1);
    public static T? MinBy<T, TKey>(this IEnumerable<T> source, Func<T, TKey> key, IComparer<TKey>? comparer = null) => Best(source, key, comparer, -1);

    private static T? Best<T, TKey>(IEnumerable<T> source, Func<T, TKey> key, IComparer<TKey>? comparer, int sign)
    {
        comparer ??= Comparer<TKey>.Default;
        using var items = source.GetEnumerator();
        if (!items.MoveNext())
        {
            if (default(T) is null) return default;
            throw new InvalidOperationException("Sequence contains no elements");
        }
        var best = items.Current;
        var bestKey = key(best);
        while (items.MoveNext())
        {
            var k = key(items.Current);
            if (comparer.Compare(k, bestKey) * sign > 0) { best = items.Current; bestKey = k; }
        }
        return best;
    }

    public static IOrderedEnumerable<T> Order<T>(this IEnumerable<T> source, IComparer<T>? comparer = null) => source.OrderBy(x => x, comparer);
    public static IOrderedEnumerable<T> OrderDescending<T>(this IEnumerable<T> source, IComparer<T>? comparer = null) => source.OrderByDescending(x => x, comparer);

    public static IEnumerable<T> TakeLast<T>(this IEnumerable<T> source, int count)
    {
        if (count <= 0) return [];
        var all = source as IReadOnlyList<T> ?? source.ToList();
        var start = Math.Max(0, all.Count - count);
        return Enumerable.Range(start, all.Count - start).Select(i => all[i]);
    }

    public static IEnumerable<T> SkipLast<T>(this IEnumerable<T> source, int count)
    {
        var all = source as IReadOnlyList<T> ?? source.ToList();
        return all.Take(Math.Max(0, all.Count - count));
    }

    public static IEnumerable<(TFirst First, TSecond Second)> Zip<TFirst, TSecond>(this IEnumerable<TFirst> first, IEnumerable<TSecond> second) =>
        first.Zip(second, (a, b) => (a, b));

    public static IEnumerable<T[]> Chunk<T>(this IEnumerable<T> source, int size)
    {
        var chunk = new List<T>(size);
        foreach (var item in source)
        {
            chunk.Add(item);
            if (chunk.Count == size) { yield return chunk.ToArray(); chunk.Clear(); }
        }
        if (chunk.Count > 0) yield return chunk.ToArray();
    }

    public static T FirstOrDefault<T>(this IEnumerable<T> source, T defaultValue)
    {
        foreach (var item in source) return item;
        return defaultValue;
    }

    public static T FirstOrDefault<T>(this IEnumerable<T> source, Func<T, bool> predicate, T defaultValue)
    {
        foreach (var item in source) if (predicate(item)) return item;
        return defaultValue;
    }

    public static T LastOrDefault<T>(this IEnumerable<T> source, T defaultValue)
    {
        var found = false;
        var last = defaultValue;
        foreach (var item in source) { last = item; found = true; }
        return found ? last : defaultValue;
    }

    public static T SingleOrDefault<T>(this IEnumerable<T> source, Func<T, bool> predicate, T defaultValue)
    {
        var matches = source.Where(predicate).Take(2).ToList();
        return matches.Count switch { 0 => defaultValue, 1 => matches[0], _ => throw new InvalidOperationException("Sequence contains more than one matching element") };
    }

    public static bool TryGetNonEnumeratedCount<T>(this IEnumerable<T> source, out int count)
    {
        switch (source)
        {
            case ICollection<T> c: count = c.Count; return true;
            case IReadOnlyCollection<T> r: count = r.Count; return true;
            default: count = 0; return false;
        }
    }

    // ---- tasks, streams, processes, HTTP ----
    public static void Write(this Stream stream, byte[] buffer) => stream.Write(buffer, 0, buffer.Length);
    public static Task WriteAsync(this Stream stream, byte[] buffer, CancellationToken cancellation) => stream.WriteAsync(buffer, 0, buffer.Length, cancellation);
    public static Task<int> ReadAsync(this Stream stream, byte[] buffer, CancellationToken cancellation) => stream.ReadAsync(buffer, 0, buffer.Length, cancellation);

    public static Task WriteLineAsync(this TextWriter writer, ReadOnlyMemory<char> text, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        return writer.WriteLineAsync(text.ToString());
    }

    public static Task WriteAsync(this TextWriter writer, ReadOnlyMemory<char> text, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        return writer.WriteAsync(text.ToString());
    }

    /// <summary>.NET Framework cannot cancel a pending read; this stops waiting for it, and the caller closes the stream.</summary>
    public static Task<string?> ReadLineAsync(this TextReader reader, CancellationToken cancellation) =>
        reader.ReadLineAsync().WaitAsync(cancellation)!;

    /// <summary>.NET 8 returns ValueTask here and callers write .AsTask(); on .NET Framework it is already a Task.</summary>
    public static Task<T> AsTask<T>(this Task<T> task) => task;

    public static Task<string> ReadToEndAsync(this TextReader reader, CancellationToken cancellation) =>
        reader.ReadToEndAsync().WaitAsync(cancellation);

    public static Task<string> ReadAsStringAsync(this HttpContent content, CancellationToken cancellation) =>
        content.ReadAsStringAsync().WaitAsync(cancellation);

    public static Task<byte[]> ReadAsByteArrayAsync(this HttpContent content, CancellationToken cancellation) =>
        content.ReadAsByteArrayAsync().WaitAsync(cancellation);

    public static Task<Stream> ReadAsStreamAsync(this HttpContent content, CancellationToken cancellation) =>
        content.ReadAsStreamAsync().WaitAsync(cancellation);

    public static Task CopyToAsync(this HttpContent content, Stream stream, CancellationToken cancellation) =>
        content.CopyToAsync(stream).WaitAsync(cancellation);

    public static async Task<string> GetStringAsync(this HttpClient client, string requestUri, CancellationToken cancellation)
    {
        using var response = await client.GetAsync(requestUri, cancellation).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
    }

    public static void Kill(this Process process, bool entireProcessTree)
    {
        if (!entireProcessTree) { process.Kill(); return; }
        // taskkill /T ends the children too, as .NET 8's Kill(true) does.
        using var kill = Process.Start(new ProcessStartInfo("taskkill", $"/PID {process.Id} /T /F") { CreateNoWindow = true, UseShellExecute = false });
        kill?.WaitForExit(10000);
        if (!process.HasExited) process.Kill();
    }

    public static Task WaitForExitAsync(this Process process, CancellationToken cancellation = default)
    {
        if (process.HasExited) return Task.CompletedTask;
        var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => exited.TrySetResult(true);
        if (process.HasExited) exited.TrySetResult(true);
        return exited.Task.WaitAsync(cancellation);
    }
}

internal static class FrameworkTaskMembers
{
    extension(Task task)
    {
        public bool IsCompletedSuccessfully => task.Status == TaskStatus.RanToCompletion;

        public async Task WaitAsync(CancellationToken cancellation)
        {
            if (task.IsCompleted || !cancellation.CanBeCanceled) { await task.ConfigureAwait(false); return; }
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellation.Register(() => cancelled.TrySetCanceled(cancellation)))
                await (await Task.WhenAny(task, cancelled.Task).ConfigureAwait(false)).ConfigureAwait(false);
        }

        public Task WaitAsync(TimeSpan timeout) => task.WaitAsync(timeout, CancellationToken.None);

        public async Task WaitAsync(TimeSpan timeout, CancellationToken cancellation)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            var delay = Task.Delay(timeout, limit.Token);
            var first = await Task.WhenAny(task, delay).ConfigureAwait(false);
            if (first == delay)
            {
                cancellation.ThrowIfCancellationRequested();
                throw new TimeoutException("The operation has timed out.");
            }
            limit.Cancel();
            await task.ConfigureAwait(false);
        }
    }

    extension<T>(Task<T> task)
    {
        public async Task<T> WaitAsync(CancellationToken cancellation)
        {
            await ((Task)task).WaitAsync(cancellation).ConfigureAwait(false);
            return await task.ConfigureAwait(false);
        }

        public async Task<T> WaitAsync(TimeSpan timeout)
        {
            await ((Task)task).WaitAsync(timeout).ConfigureAwait(false);
            return await task.ConfigureAwait(false);
        }

        public async Task<T> WaitAsync(TimeSpan timeout, CancellationToken cancellation)
        {
            await ((Task)task).WaitAsync(timeout, cancellation).ConfigureAwait(false);
            return await task.ConfigureAwait(false);
        }
    }
}
#endif
