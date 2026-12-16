#if NETFRAMEWORK
// Revit 2023 and 2024 run .NET Framework 4.8 (docs/REVIT_VERSIONS.md). The C# compiler needs these types for features
// Octopus uses (records, init, required); .NET 8 has them built in. Compiled only for the 2023 and 2024 builds.

namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit { }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Field | AttributeTargets.Property, Inherited = false)]
    internal sealed class RequiredMemberAttribute : Attribute { }

    [AttributeUsage(AttributeTargets.All, AllowMultiple = true, Inherited = false)]
    internal sealed class CompilerFeatureRequiredAttribute(string featureName) : Attribute
    {
        public string FeatureName { get; } = featureName;
        public bool IsOptional { get; init; }
    }
}

namespace System.Diagnostics.CodeAnalysis
{
    [AttributeUsage(AttributeTargets.Constructor, Inherited = false)]
    internal sealed class SetsRequiredMembersAttribute : Attribute { }

    // Nullable-analysis attributes; another library's internal copies are not visible to Octopus.
    [AttributeUsage(AttributeTargets.Parameter, Inherited = false)]
    internal sealed class MaybeNullWhenAttribute(bool returnValue) : Attribute { public bool ReturnValue { get; } = returnValue; }
    [AttributeUsage(AttributeTargets.Parameter, Inherited = false)]
    internal sealed class NotNullWhenAttribute(bool returnValue) : Attribute { public bool ReturnValue { get; } = returnValue; }
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Parameter | AttributeTargets.Property | AttributeTargets.ReturnValue, Inherited = false)]
    internal sealed class NotNullAttribute : Attribute { }
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Parameter | AttributeTargets.Property | AttributeTargets.ReturnValue, Inherited = false)]
    internal sealed class MaybeNullAttribute : Attribute { }
    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Parameter, Inherited = false)]
    internal sealed class DoesNotReturnAttribute : Attribute { }
    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Property, AllowMultiple = true, Inherited = false)]
    internal sealed class MemberNotNullAttribute(params string[] members) : Attribute { public string[] Members { get; } = members; }
    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Property, AllowMultiple = true, Inherited = false)]
    internal sealed class MemberNotNullWhenAttribute(bool returnValue, params string[] members) : Attribute
    {
        public bool ReturnValue { get; } = returnValue;
        public string[] Members { get; } = members;
    }
}

namespace System
{
    /// <summary>A calendar day, as .NET 8's DateOnly, for the members Octopus uses. Saved in JSON as "yyyy-MM-dd", the
    /// same text .NET 8 writes, so a rule book saved in one Revit reads the same in another.</summary>
    [Text.Json.Serialization.JsonConverter(typeof(DateOnlyJsonConverter))]
    public readonly struct DateOnly : IComparable<DateOnly>, IEquatable<DateOnly>, IFormattable
    {
        private readonly DateTime day;
        private DateOnly(DateTime value) => day = value.Date;
        public DateOnly(int year, int month, int day) => this.day = new DateTime(year, month, day);
        public int Year => day.Year;
        public int Month => day.Month;
        public int Day => day.Day;
        public static DateOnly FromDateTime(DateTime value) => new(value);
        public DateTime ToDateTime(TimeSpan time) => day + time;
        public DateOnly AddDays(int days) => new(day.AddDays(days));
        public DateOnly AddMonths(int months) => new(day.AddMonths(months));
        public DateOnly AddYears(int years) => new(day.AddYears(years));
        public int CompareTo(DateOnly other) => day.CompareTo(other.day);
        public bool Equals(DateOnly other) => day == other.day;
        public override bool Equals(object? obj) => obj is DateOnly other && Equals(other);
        public override int GetHashCode() => day.GetHashCode();
        public override string ToString() => day.ToString("yyyy-MM-dd", Globalization.CultureInfo.InvariantCulture);
        public string ToString(string? format) => day.ToString(format ?? "yyyy-MM-dd", Globalization.CultureInfo.CurrentCulture);
        public string ToString(string? format, IFormatProvider? provider) => day.ToString(format ?? "yyyy-MM-dd", provider);
        public static DateOnly ParseExact(string text, string format, IFormatProvider? provider) => new(DateTime.ParseExact(text, format, provider));
        public static bool operator <(DateOnly a, DateOnly b) => a.day < b.day;
        public static bool operator >(DateOnly a, DateOnly b) => a.day > b.day;
        public static bool operator <=(DateOnly a, DateOnly b) => a.day <= b.day;
        public static bool operator >=(DateOnly a, DateOnly b) => a.day >= b.day;
        public static bool operator ==(DateOnly a, DateOnly b) => a.day == b.day;
        public static bool operator !=(DateOnly a, DateOnly b) => a.day != b.day;
    }

    public sealed class DateOnlyJsonConverter : Text.Json.Serialization.JsonConverter<DateOnly>
    {
        public override DateOnly Read(ref Text.Json.Utf8JsonReader reader, Type typeToConvert, Text.Json.JsonSerializerOptions options) =>
            DateOnly.ParseExact(reader.GetString() ?? "", "yyyy-MM-dd", Globalization.CultureInfo.InvariantCulture);
        public override void Write(Text.Json.Utf8JsonWriter writer, DateOnly value, Text.Json.JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString());
    }
}

namespace System.Net.Http.Json
{
    /// <summary>JsonContent.Create, as .NET 8 has it: the value as UTF-8 JSON with the application/json type.</summary>
    internal static class JsonContent
    {
        public static HttpContent Create<T>(T inputValue, Headers.MediaTypeHeaderValue? mediaType = null, Text.Json.JsonSerializerOptions? options = null)
        {
            var content = new StringContent(Text.Json.JsonSerializer.Serialize(inputValue, options), Text.Encoding.UTF8, "application/json");
            if (mediaType is not null) content.Headers.ContentType = mediaType;
            return content;
        }
    }
}

namespace System
{
    /// <summary>A position from the start or the end of a sequence (x[^1]), as .NET 8 has it.</summary>
    public readonly struct Index : IEquatable<Index>
    {
        private readonly int value;
        public Index(int value, bool fromEnd = false)
        {
            if (value < 0) throw new ArgumentOutOfRangeException(nameof(value), "Index must not be negative.");
            this.value = fromEnd ? ~value : value;
        }
        private Index(int value) => this.value = value;
        public static Index Start => new(0);
        public static Index End => new(~0);
        public static Index FromStart(int value) => new(value, false);
        public static Index FromEnd(int value) => new(value, true);
        public int Value => value < 0 ? ~value : value;
        public bool IsFromEnd => value < 0;
        public int GetOffset(int length) => IsFromEnd ? length + value + 1 : value;
        public static implicit operator Index(int value) => FromStart(value);
        public bool Equals(Index other) => value == other.value;
        public override bool Equals(object? obj) => obj is Index other && Equals(other);
        public override int GetHashCode() => value;
        public override string ToString() => IsFromEnd ? "^" + Value : Value.ToString(Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>A start and end index (x[1..^1]), as .NET 8 has it.</summary>
    public readonly struct Range : IEquatable<Range>
    {
        public Index Start { get; }
        public Index End { get; }
        public Range(Index start, Index end) { Start = start; End = end; }
        public static Range StartAt(Index start) => new(start, Index.End);
        public static Range EndAt(Index end) => new(Index.Start, end);
        public static Range All => new(Index.Start, Index.End);
        public (int Offset, int Length) GetOffsetAndLength(int length)
        {
            var start = Start.GetOffset(length);
            var end = End.GetOffset(length);
            if ((uint)end > (uint)length || (uint)start > (uint)end) throw new ArgumentOutOfRangeException(nameof(length));
            return (start, end - start);
        }
        public bool Equals(Range other) => Start.Equals(other.Start) && End.Equals(other.End);
        public override bool Equals(object? obj) => obj is Range other && Equals(other);
        public override int GetHashCode() => Start.GetHashCode() * 31 + End.GetHashCode();
        public override string ToString() => Start + ".." + End;
    }
}

namespace System.Collections.Generic
{
    internal static class KeyValuePair
    {
        public static KeyValuePair<TKey, TValue> Create<TKey, TValue>(TKey key, TValue value) => new(key, value);
    }

    /// <summary>Compares objects by reference only, as .NET 8's ReferenceEqualityComparer does.</summary>
    internal sealed class ReferenceEqualityComparer : IEqualityComparer<object?>, Collections.IEqualityComparer
    {
        private ReferenceEqualityComparer() { }
        public static ReferenceEqualityComparer Instance { get; } = new();
        public new bool Equals(object? x, object? y) => ReferenceEquals(x, y);
        public int GetHashCode(object? obj) => Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj!);
    }

    /// <summary>The members of .NET 8's PriorityQueue that Octopus uses: a binary min-heap by priority.</summary>
    internal sealed class PriorityQueue<TElement, TPriority>(IComparer<TPriority>? comparer = null)
    {
        private readonly List<(TElement Element, TPriority Priority)> heap = [];
        private readonly IComparer<TPriority> order = comparer ?? Comparer<TPriority>.Default;
        public int Count => heap.Count;

        public void Enqueue(TElement element, TPriority priority)
        {
            heap.Add((element, priority));
            for (var i = heap.Count - 1; i > 0;)
            {
                var parent = (i - 1) / 2;
                if (order.Compare(heap[i].Priority, heap[parent].Priority) >= 0) break;
                (heap[i], heap[parent]) = (heap[parent], heap[i]);
                i = parent;
            }
        }

        public TElement Peek() => heap.Count == 0 ? throw new InvalidOperationException("The queue is empty.") : heap[0].Element;

        public TElement Dequeue() => TryDequeue(out var element, out _) ? element : throw new InvalidOperationException("The queue is empty.");

        public bool TryDequeue(out TElement element, out TPriority priority)
        {
            if (heap.Count == 0) { element = default!; priority = default!; return false; }
            (element, priority) = heap[0];
            var last = heap[heap.Count - 1];
            heap.RemoveAt(heap.Count - 1);
            if (heap.Count == 0) return true;
            heap[0] = last;
            for (var i = 0; ;)
            {
                int left = 2 * i + 1, right = left + 1, smallest = i;
                if (left < heap.Count && order.Compare(heap[left].Priority, heap[smallest].Priority) < 0) smallest = left;
                if (right < heap.Count && order.Compare(heap[right].Priority, heap[smallest].Priority) < 0) smallest = right;
                if (smallest == i) break;
                (heap[i], heap[smallest]) = (heap[smallest], heap[i]);
                i = smallest;
            }
            return true;
        }

        public void Clear() => heap.Clear();
    }
}

namespace System.Security.Cryptography
{
    internal static class CryptographicOperations
    {
        public static void ZeroMemory(byte[]? buffer) { if (buffer is not null) Array.Clear(buffer, 0, buffer.Length); }

        [Runtime.CompilerServices.MethodImpl(Runtime.CompilerServices.MethodImplOptions.NoInlining | Runtime.CompilerServices.MethodImplOptions.NoOptimization)]
        public static bool FixedTimeEquals(byte[] left, byte[] right)
        {
            if (left.Length != right.Length) return false;
            var difference = 0;
            for (var i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }
    }
}

namespace System.IO
{
    internal sealed class EnumerationOptions
    {
        public bool RecurseSubdirectories { get; set; }
        public bool IgnoreInaccessible { get; set; } = true;
    }
}
#endif
