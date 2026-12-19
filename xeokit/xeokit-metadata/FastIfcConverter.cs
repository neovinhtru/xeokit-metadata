using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xbim.Common;
using Xbim.Common.Metadata;
using Xbim.Ifc4.Interfaces;

namespace XeokitMetadata {

  /// <summary>
  ///   Thrown when the fast engine cannot handle a file the way xbim would
  ///   (unknown schema, malformed STEP...). The caller falls back to xbim.
  /// </summary>
  public sealed class FastEngineNotSupportedException : Exception {
    public FastEngineNotSupportedException(string message) : base(message) { }
  }

  /// <summary>
  ///   Thrown when the IFC file itself is damaged (truncated, zero-filled
  ///   tail from an interrupted copy/download). No engine can convert it, so
  ///   the caller must not fall back to xbim (which can spin for a very long
  ///   time on such input).
  /// </summary>
  public sealed class IfcFileCorruptException : Exception {
    public IfcFileCorruptException(string message) : base(message) { }
  }

  /// <summary>Cheap integrity check of a STEP file, reading only its tail.</summary>
  public static class IfcFileIntegrity {
    private const string Terminator = "END-ISO-10303-21;";

    /// <exception cref="IfcFileCorruptException">The file is truncated or zero-filled.</exception>
    public static void Check(string ifcPath) {
      using var fs = new FileStream(ifcPath, FileMode.Open, FileAccess.Read, FileShare.Read,
        bufferSize: 1, FileOptions.RandomAccess);
      var length = fs.Length;
      if (length == 0) throw new IfcFileCorruptException("The IFC file is empty.");

      const int block = 1 << 20;
      var buf = new byte[block];

      // Find the last non-zero byte. NUL never occurs in valid STEP text: a
      // zero-filled tail means the file was preallocated and never fully
      // written (interrupted copy, download or sync).
      var dataEnd = length;
      while (dataEnd > 0) {
        var n = (int)Math.Min(block, dataEnd);
        fs.Position = dataEnd - n;
        fs.ReadExactly(buf, 0, n);
        var i = buf.AsSpan(0, n).LastIndexOfAnyExcept((byte)0);
        if (i >= 0) { dataEnd = dataEnd - n + i + 1; break; }
        dataEnd -= n;
      }
      if (dataEnd < length) {
        throw new IfcFileCorruptException(
          $"The IFC file is incomplete: {length - dataEnd:N0} bytes " +
          $"({(length - dataEnd) / (1024.0 * 1024.0):F1} MB, from offset {dataEnd:N0} to the end) " +
          "are zero-filled, typically left by an interrupted copy or download. " +
          "Copy or export the file again.");
      }

      // A complete STEP file ends with END-ISO-10303-21; (trailing whitespace allowed).
      var tail = (int)Math.Min(4096, length);
      fs.Position = length - tail;
      fs.ReadExactly(buf, 0, tail);
      var span = buf.AsSpan(0, tail).TrimEnd(" \t\r\n\u001a"u8);
      if (!span.EndsWith(Encoding.ASCII.GetBytes(Terminator))) {
        throw new IfcFileCorruptException(
          $"The IFC file is truncated: it does not end with '{Terminator}'. " +
          "Copy or export the file again.");
      }
    }
  }

  /// <summary>
  ///   High-throughput IFC (STEP Part 21) to xeokit metadata JSON converter.
  ///
  ///   Produces the same JSON as <see cref="MetaModel"/> + xbim, but instead
  ///   of materialising the whole model it:
  ///   <list type="bullet">
  ///     <item>memory-maps the file and parses it on all cores, in chunks
  ///       split at record boundaries;</item>
  ///     <item>skips every record it does not need (geometry, quantities,
  ///       styles... usually most of the file) with a vectorised scan;</item>
  ///     <item>builds the inverse relations (IsDefinedBy, IsDecomposedBy,
  ///       ContainsElements) as flat indexes once, in O(N);</item>
  ///     <item>renders the JSON on all cores and writes it in order.</item>
  ///   </list>
  ///   xbim is only used for its schema metadata (type names, which types are
  ///   spatial / building elements, value types), so the semantics match.
  /// </summary>
  public static unsafe class FastIfcConverter {

    /// <summary>Converts <paramref name="ifcPath"/> to metadata JSON.</summary>
    /// <param name="maxThreads">Worker threads; &lt;= 0 means all cores.</param>
    public static void Convert(string ifcPath, string jsonPath, int maxThreads = 0) {
      if (maxThreads <= 0) maxThreads = Environment.ProcessorCount;

      var fileLength = new FileInfo(ifcPath).Length;
      if (fileLength == 0) throw new FastEngineNotSupportedException("Empty file.");

      using var mmf = MemoryMappedFile.CreateFromFile(
        ifcPath, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
      using var view = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
      byte* basePtr = null;
      view.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
      try {
        basePtr += view.PointerOffset;
        var end = basePtr + fileLength;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var timing = Environment.GetEnvironmentVariable("XEOKIT_TIMING") == "1";
        void Mark(string phase) {
          if (timing) Console.WriteLine($"  {phase,-10} {sw.ElapsedMilliseconds,6} ms");
          sw.Restart();
        }

        var header = StepHeader.Parse(basePtr, end, out var dataStart);
        var schema = SchemaInfo.For(header.SchemaId);
        Mark("schema");

        var model = ModelData.Load(schema, dataStart, end, maxThreads);
        Mark("parse");
        var tree = new Hierarchy(model);
        var entries = tree.Build();
        Mark("hierarchy");

        JsonOutput.Write(jsonPath, header, schema, model, tree, entries, maxThreads);
        Mark("write");
      } finally {
        view.SafeMemoryMappedViewHandle.ReleasePointer();
      }
    }

    // =====================================================================
    //  STEP header
    // =====================================================================

    internal sealed class StepHeader {
      public string Author = "";
      public string TimeStamp;
      public string OriginatingSystem = "";
      public string SchemaId;
      public string SchemaText;

      public static StepHeader Parse(byte* start, byte* end, out byte* dataStart) {
        var h = new StepHeader();
        var r = new Reader(start, end);
        var sawSchema = false;

        // Header records until "DATA;"
        while (true) {
          r.Ws();
          if (r.P >= end) throw new FastEngineNotSupportedException("DATA section not found.");
          var kw = r.Keyword();
          if (kw.Length == 0) { r.P++; continue; }

          if (Eq(kw, "DATA")) {
            r.Ws();
            if (r.P < end && *r.P == '(') {
              // Parametrised DATA sections (multi-section files) are rare: let xbim handle them.
              throw new FastEngineNotSupportedException("Parametrised DATA section.");
            }
            if (!r.Eat((byte)';')) throw new FastEngineNotSupportedException("Malformed DATA keyword.");
            dataStart = r.P;
            break;
          }

          if (Eq(kw, "FILE_NAME")) {
            r.Ws(); r.Expect((byte)'(');
            r.SkipValue(); r.Comma();                  // name
            h.TimeStamp = r.ReadStringOrNull(null); r.Comma();
            var authors = r.ReadStringList();          // author
            h.Author = string.Join(";", authors);
            r.Comma();
            r.SkipValue(); r.Comma();                  // organization
            r.SkipValue(); r.Comma();                  // preprocessor_version
            h.OriginatingSystem = r.ReadStringOrNull(null) ?? "";
            r.SkipToRecordEnd();
          } else if (Eq(kw, "FILE_SCHEMA")) {
            r.Ws(); r.Expect((byte)'(');
            var schemas = r.ReadStringList();
            if (schemas.Count != 1) {
              throw new FastEngineNotSupportedException($"FILE_SCHEMA with {schemas.Count} schemas.");
            }
            h.SchemaId = schemas[0];
            sawSchema = true;
            r.SkipToRecordEnd();
          } else {
            r.SkipToRecordEnd();
          }
        }

        if (!sawSchema) throw new FastEngineNotSupportedException("FILE_SCHEMA not found.");
        return h;
      }

      private static bool Eq(ReadOnlySpan<byte> a, string b) {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
      }
    }

    // =====================================================================
    //  Schema metadata (from xbim reflection, computed once per schema)
    // =====================================================================

    internal enum Kind : byte {
      Skip = 0,
      Object,
      RelAggregates,
      RelContained,
      RelDefinesByProperties,
      PropertySet,
      PropertySingleValue
    }

    internal enum Category : byte {
      Other = 0,
      Element,   // IfcBuiltElement (4x3) or IIfcBuildingElement: emitted with property sets
      Spatial    // IIfcSpatialStructureElement: emitted with its contained elements
    }

    internal sealed class EntityInfo {
      public Kind Kind;
      public Category Category;
      public bool IsProject;
      public string TypeName;
      /// <summary>Order in which xbim enumerates this concrete type in Instances.Where&lt;T&gt;.</summary>
      public int Rank;
    }

    internal enum ValueKind : byte { String, Real, Integer, Boolean, Logical, Other }

    internal sealed class ValueTypeInfo {
      public ValueKind Kind;
      public string OtherText;
    }

    internal sealed class SchemaInfo {
      public ByteKeyTable<EntityInfo> Entities;
      public ByteKeyTable<ValueTypeInfo> Values;
      public string SchemaText;

      private static readonly Dictionary<IEntityFactory, SchemaInfo> Cache = new();

      private static IEntityFactory[] Factories() => new IEntityFactory[] {
        new Xbim.Ifc2x3.EntityFactoryIfc2x3(),
        new Xbim.Ifc4.EntityFactoryIfc4(),
        new Xbim.Ifc4x3.EntityFactoryIfc4x3Add2()
      };

      public static SchemaInfo For(string schemaId) {
        // Only schemas whose id matches a factory exactly; anything exotic
        // (IFC2X2_FINAL, IFC4X1, IFC4X3_RC2, ...) goes through xbim.
        var factory = Factories().FirstOrDefault(f =>
          f.SchemasIds.Any(s => string.Equals(s, schemaId, StringComparison.OrdinalIgnoreCase)));
        if (factory == null) {
          throw new FastEngineNotSupportedException($"Schema '{schemaId}' is not handled by the fast engine.");
        }

        lock (Cache) {
          var key = Cache.Keys.FirstOrDefault(k => k.GetType() == factory.GetType());
          SchemaInfo info;
          if (key == null) {
            info = Build(factory);
            Cache[factory] = info;
          } else {
            info = Cache[key];
          }

          // Same rewrite xbim applies to the header (first id the file's id starts with).
          var text = factory.SchemasIds.FirstOrDefault(s =>
            schemaId.StartsWith(s, StringComparison.OrdinalIgnoreCase)) ?? schemaId;
          return new SchemaInfo { Entities = info.Entities, Values = info.Values, SchemaText = text };
        }
      }

      private static SchemaInfo Build(IEntityFactory factory) {
        var md = ExpressMetaData.GetMetadata(factory);
        var entities = new ByteKeyTable<EntityInfo>(4096);

        Type builtElement = typeof(Xbim.Ifc4x3.ProductExtension.IfcBuiltElement);

        // xbim's Where<TInterface> enumerates concrete types in this order.
        Dictionary<Type, int> RankOf(Type iface) {
          var d = new Dictionary<Type, int>();
          var i = 0;
          foreach (var et in md.ExpressTypesImplementing(iface)) {
            if (et.Type.IsAbstract) continue;
            if (!d.ContainsKey(et.Type)) d[et.Type] = i++;
          }
          return d;
        }

        var rankAgg = RankOf(typeof(IIfcRelAggregates));
        var rankCont = RankOf(typeof(IIfcRelContainedInSpatialStructure));
        var rankDef = RankOf(typeof(IIfcRelDefinesByProperties));
        var rankProj = RankOf(typeof(IIfcProject));

        foreach (var et in md.Types()) {
          var t = et.Type;
          if (t.IsAbstract || t.IsInterface) continue;
          var info = new EntityInfo { TypeName = t.Name };

          if (rankAgg.TryGetValue(t, out var r)) { info.Kind = Kind.RelAggregates; info.Rank = r; }
          else if (rankCont.TryGetValue(t, out r)) { info.Kind = Kind.RelContained; info.Rank = r; }
          else if (rankDef.TryGetValue(t, out r)) { info.Kind = Kind.RelDefinesByProperties; info.Rank = r; }
          else if (typeof(IIfcPropertySet).IsAssignableFrom(t)) info.Kind = Kind.PropertySet;
          else if (typeof(IIfcPropertySingleValue).IsAssignableFrom(t)) info.Kind = Kind.PropertySingleValue;
          else if (typeof(IIfcObjectDefinition).IsAssignableFrom(t)) {
            info.Kind = Kind.Object;
            // Same precedence as the switch in MetaModel.extractHierarchy.
            if (builtElement.IsAssignableFrom(t)) info.Category = Category.Element;
            else if (typeof(IIfcSpatialStructureElement).IsAssignableFrom(t)) info.Category = Category.Spatial;
            else if (typeof(IIfcBuildingElement).IsAssignableFrom(t)) info.Category = Category.Element;
            if (rankProj.TryGetValue(t, out r)) { info.IsProject = true; info.Rank = r; }
          } else {
            continue; // Skip: not in table
          }

          entities.Add(et.ExpressNameUpper, info);
        }

        // Defined value types (IfcLabel, IfcLengthMeasure, ...) used in NominalValue.
        var values = new ByteKeyTable<ValueTypeInfo>(2048);
        var ns = factory.GetType().Namespace;
        foreach (var t in factory.GetType().Assembly.GetTypes()) {
          if (!t.IsValueType || t.Namespace == null) continue;
          if (!(t.Namespace == ns || t.Namespace.StartsWith(ns + ".", StringComparison.Ordinal))) continue;
          if (!typeof(IExpressValueType).IsAssignableFrom(t)) continue;

          Type underlying;
          try {
            underlying = ((IExpressValueType)Activator.CreateInstance(t)).UnderlyingSystemType;
          } catch {
            continue;
          }
          var vk = new ValueTypeInfo();
          if (underlying == typeof(string)) vk.Kind = ValueKind.String;
          else if (underlying == typeof(double)) vk.Kind = ValueKind.Real;
          else if (underlying == typeof(long) || underlying == typeof(int)) vk.Kind = ValueKind.Integer;
          else if (underlying == typeof(bool)) vk.Kind = ValueKind.Boolean;
          else if (underlying == typeof(bool?)) vk.Kind = ValueKind.Logical;
          else { vk.Kind = ValueKind.Other; vk.OtherText = underlying.ToString(); }
          values.Add(t.Name.ToUpperInvariant(), vk);
        }

        return new SchemaInfo { Entities = entities, Values = values };
      }
    }

    /// <summary>Open-addressing table keyed by ASCII bytes, lookup without allocation.</summary>
    internal sealed class ByteKeyTable<T> where T : class {
      private byte[][] _keys;
      private T[] _vals;
      private int _mask;
      private int _count;

      public ByteKeyTable(int capacity) {
        var size = 1;
        while (size < capacity * 2) size <<= 1;
        _keys = new byte[size][];
        _vals = new T[size];
        _mask = size - 1;
      }

      public void Add(string key, T value) {
        var bytes = Encoding.ASCII.GetBytes(key);
        if (_count * 2 >= _keys.Length) Grow();
        fixed (byte* p = bytes) {
          var i = (int)Hash(p, bytes.Length) & _mask;
          while (_keys[i] != null) {
            if (_keys[i].AsSpan().SequenceEqual(bytes)) return; // first wins
            i = (i + 1) & _mask;
          }
          _keys[i] = bytes;
          _vals[i] = value;
          _count++;
        }
      }

      private void Grow() {
        var oldK = _keys; var oldV = _vals;
        _keys = new byte[oldK.Length * 2][];
        _vals = new T[oldK.Length * 2];
        _mask = _keys.Length - 1;
        _count = 0;
        for (var j = 0; j < oldK.Length; j++) {
          if (oldK[j] == null) continue;
          fixed (byte* p = oldK[j]) {
            var i = (int)Hash(p, oldK[j].Length) & _mask;
            while (_keys[i] != null) i = (i + 1) & _mask;
            _keys[i] = oldK[j]; _vals[i] = oldV[j]; _count++;
          }
        }
      }

      [MethodImpl(MethodImplOptions.AggressiveInlining)]
      public T Get(byte* p, int len) {
        var i = (int)Hash(p, len) & _mask;
        while (true) {
          var k = _keys[i];
          if (k == null) return null;
          if (k.Length == len && new ReadOnlySpan<byte>(p, len).SequenceEqual(k)) return _vals[i];
          i = (i + 1) & _mask;
        }
      }

      [MethodImpl(MethodImplOptions.AggressiveInlining)]
      private static uint Hash(byte* p, int len) {
        uint h = 2166136261;
        for (var i = 0; i < len; i++) { h ^= p[i]; h *= 16777619; }
        return h;
      }
    }

    // =====================================================================
    //  STEP token reader
    // =====================================================================

    internal ref struct Reader {
      public byte* P;
      public readonly byte* End;

      public Reader(byte* p, byte* end) { P = p; End = end; }

      [MethodImpl(MethodImplOptions.AggressiveInlining)]
      public void Ws() {
        while (P < End) {
          var c = *P;
          if (c == ' ' || c == '\n' || c == '\r' || c == '\t') { P++; continue; }
          if (c == '/' && P + 1 < End && P[1] == '*') { SkipComment(); continue; }
          break;
        }
      }

      private void SkipComment() {
        P += 2;
        while (P + 1 < End && !(P[0] == '*' && P[1] == '/')) P++;
        P = P + 2 <= End ? P + 2 : End;
      }

      public bool Eat(byte c) {
        Ws();
        if (P < End && *P == c) { P++; return true; }
        return false;
      }

      public void Expect(byte c) {
        if (!Eat(c)) throw Malformed($"expected '{(char)c}'");
      }

      public void Comma() => Expect((byte)',');

      public FastEngineNotSupportedException Malformed(string what) {
        // Show the bytes at the failure so a bad file can be located.
        var len = (int)Math.Max(0, Math.Min(60, End - P));
        var ctx = new StringBuilder(len);
        for (var i = 0; i < len; i++) {
          var b = P[i];
          ctx.Append(b == '\r' ? "\\r" : b == '\n' ? "\\n" : b >= 0x20 && b < 0x7f ? ((char)b).ToString() : "?");
        }
        return new($"Malformed STEP data ({what}) at: \"{ctx}\"");
      }

      /// <summary>Reads [A-Za-z0-9_-] (keywords, type names).</summary>
      public ReadOnlySpan<byte> Keyword() {
        Ws();
        var s = P;
        while (P < End) {
          var c = *P;
          if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-' ||
              (c >= 'a' && c <= 'z')) P++;
          else break;
        }
        return new ReadOnlySpan<byte>(s, (int)(P - s));
      }

      public int Label() {
        // at '#'
        P++;
        long v = 0;
        var s = P;
        while (P < End && *P >= '0' && *P <= '9') { v = v * 10 + (*P - '0'); P++; }
        if (P == s || v > int.MaxValue) throw Malformed("entity label");
        return (int)v;
      }

      /// <summary>Positions after the closing quote; returns the raw content span.</summary>
      public void ScanString(out byte* contentStart, out int contentLen, out bool needsUnescape) {
        // at '\''
        P++;
        contentStart = P;
        needsUnescape = false;
        while (true) {
          var i = new ReadOnlySpan<byte>(P, (int)Math.Min(End - P, int.MaxValue)).IndexOf((byte)'\'');
          if (i < 0) throw Malformed("unterminated string");
          P += i + 1;
          if (P < End && *P == '\'') { P++; needsUnescape = true; continue; }
          break;
        }
        contentLen = (int)(P - 1 - contentStart);
        if (!needsUnescape &&
            new ReadOnlySpan<byte>(contentStart, contentLen).IndexOf((byte)'\\') >= 0) {
          needsUnescape = true;
        }
      }

      public void SkipValue() {
        Ws();
        if (P >= End) throw Malformed("unexpected end");
        var c = *P;
        if (c == '\'') { ScanString(out _, out _, out _); return; }
        if (c == '"') {
          var i = new ReadOnlySpan<byte>(P + 1, (int)Math.Min(End - P - 1, int.MaxValue)).IndexOf((byte)'"');
          if (i < 0) throw Malformed("unterminated binary");
          P += i + 2;
          return;
        }
        if (c == '(') { SkipList(); return; }
        // Simple token or typed value NAME(...)
        while (P < End) {
          c = *P;
          if (c == ',' || c == ')' || c == ';') return;
          if (c == '(') { SkipList(); return; }
          if (c == '/' && P + 1 < End && P[1] == '*') return;
          P++;
        }
      }

      public void SkipList() {
        // at '('
        P++;
        Ws();
        if (P < End && *P == ')') { P++; return; }
        while (true) {
          SkipValue();
          Ws();
          if (P >= End) throw Malformed("unterminated list");
          if (*P == ',') { P++; continue; }
          if (*P == ')') { P++; return; }
          throw Malformed("list separator");
        }
      }

      public void SkipAttributes(int n) {
        for (var i = 0; i < n; i++) { SkipValue(); Comma(); }
      }

      /// <summary>Skips to just after the ';' terminating the current record.</summary>
      public void SkipToRecordEnd() {
        while (true) {
          var span = new ReadOnlySpan<byte>(P, (int)Math.Min(End - P, int.MaxValue));
          var i = span.IndexOfAny((byte)';', (byte)'\'', (byte)'/');
          if (i < 0) throw Malformed("unterminated record");
          P += i;
          var c = *P;
          if (c == ';') { P++; return; }
          if (c == '\'') { ScanString(out _, out _, out _); continue; }
          if (P + 1 < End && P[1] == '*') SkipComment(); else P++;
        }
      }

      public int RefOrZero() {
        Ws();
        if (P < End && *P == '#') return Label();
        SkipValue();
        return 0;
      }

      /// <summary>Appends the entity references of a list to <paramref name="pool"/>.</summary>
      public void RefList(List<int> pool, out int off, out int count) {
        off = pool.Count;
        count = 0;
        Ws();
        if (P >= End || *P != '(') { SkipValue(); return; }
        P++;
        Ws();
        if (P < End && *P == ')') { P++; return; }
        while (true) {
          Ws();
          if (P < End && *P == '#') pool.Add(Label()); else SkipValue();
          Ws();
          if (P >= End) throw Malformed("unterminated list");
          if (*P == ',') { P++; continue; }
          if (*P == ')') { P++; break; }
          throw Malformed("list separator");
        }
        count = pool.Count - off;
      }

      public string ReadStringOrNull(StringCache cache) {
        Ws();
        if (P < End && *P == '\'') {
          ScanString(out var s, out var len, out var unescape);
          return Strings.Decode(s, len, unescape, cache);
        }
        SkipValue();
        return null;
      }

      public List<string> ReadStringList() {
        var list = new List<string>();
        Ws();
        if (P >= End || *P != '(') { SkipValue(); return list; }
        P++;
        Ws();
        if (P < End && *P == ')') { P++; return list; }
        while (true) {
          var s = ReadStringOrNull(null);
          if (s != null) list.Add(s);
          Ws();
          if (P >= End) throw Malformed("unterminated list");
          if (*P == ',') { P++; continue; }
          if (*P == ')') { P++; break; }
          throw Malformed("list separator");
        }
        return list;
      }
    }

    // =====================================================================
    //  Strings (same decoding as xbim: raw bytes -> Latin-1 chars, then
    //  XbimP21StringDecoder when the text contains '\' or ''' )
    // =====================================================================

    /// <summary>
    ///   Per-thread direct-mapped cache: raw STEP bytes -> decoded/formatted
    ///   string. Names, enum-like values and escaped (\X2\) Vietnamese text
    ///   repeat a lot, so this removes most string allocations (and GC time).
    /// </summary>
    internal sealed class StringCache {
      private const int Slots = 1 << 14;
      private const int MaxKey = 96;
      private readonly byte[][] _keys = new byte[Slots][];
      private readonly string[] _vals = new string[Slots];

      public delegate string Factory(byte* p, int len);

      [MethodImpl(MethodImplOptions.AggressiveInlining)]
      public string Get(byte* p, int len, Factory make) {
        if (len > MaxKey) return make(p, len);
        uint h = 2166136261;
        for (var i = 0; i < len; i++) { h ^= p[i]; h *= 16777619; }
        h ^= (uint)len;
        var slot = (int)(h & (Slots - 1));
        var k = _keys[slot];
        if (k != null && k.Length == len && new ReadOnlySpan<byte>(p, len).SequenceEqual(k)) {
          return _vals[slot];
        }
        var v = make(p, len);
        _keys[slot] = new ReadOnlySpan<byte>(p, len).ToArray();
        _vals[slot] = v;
        return v;
      }
    }

    internal static class Strings {
      static Strings() {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
      }

      private static readonly StringCache.Factory Plain = (p, len) => Encoding.Latin1.GetString(p, len);
      private static readonly StringCache.Factory Escaped = (p, len) => Unescape(Encoding.Latin1.GetString(p, len));

      public static string Decode(byte* p, int len, bool needsUnescape, StringCache cache) {
        if (len == 0) return string.Empty;
        var make = needsUnescape ? Escaped : Plain;
        return cache != null ? cache.Get(p, len, make) : make(p, len);
      }

      /// <summary>Port of Xbim.IO.Step21.XbimP21StringDecoder.Unescape.</summary>
      public static string Unescape(string p21) {
        var oneByte = Encoding.Latin1;
        var sb = new StringBuilder(p21.Length);
        var i = 0;
        var n = p21.Length;

        bool At(string token) => i + token.Length <= n && string.CompareOrdinal(p21, i, token, 0, token.Length) == 0;

        byte[] Hex(int chars) {
          var count = chars / 2;
          var arr = new byte[count];
          for (var k = 0; k < count; k++) {
            if (i + 2 > n) throw new FastEngineNotSupportedException("Invalid hex escape.");
            if (!byte.TryParse(p21.AsSpan(i, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out arr[k])) {
              throw new FastEngineNotSupportedException("Invalid hex escape.");
            }
            i += 2;
          }
          return arr;
        }

        while (i < n) {
          if (At("''")) { i += 2; sb.Append('\''); }
          else if (At("\\\\")) { i += 2; sb.Append('\\'); }
          else if (At("\\P")) {
            i += 2;
            if (i + 2 > n) throw new FastEngineNotSupportedException("Invalid code page escape.");
            var idx = "ABCDEFGHI".IndexOf(p21[i]);
            if (idx < 0 || p21[i + 1] != '\\') throw new FastEngineNotSupportedException("Invalid code page escape.");
            i += 2;
            oneByte = Encoding.GetEncoding("iso-8859-" + (idx + 1));
          } else if (At("\\S\\")) {
            i += 3;
            if (i >= n) throw new FastEngineNotSupportedException("Invalid \\S\\ escape.");
            sb.Append(oneByte.GetChars(new[] { (byte)(p21[i] + 128) }));
            i++;
          } else if (At("\\X\\")) {
            i += 3;
            if (i + 2 > n) throw new FastEngineNotSupportedException("Invalid \\X\\ escape.");
            sb.Append(oneByte.GetChars(Hex(2)));
          } else if (At("\\X2\\") || At("\\X4\\")) {
            var width = p21[i + 2] == '2' ? 4 : 8;
            var enc = width == 4 ? Encoding.BigEndianUnicode : new UTF32Encoding(true, false);
            i += 4;
            while (!At("\\X0\\")) {
              if (i + width + 4 > n) throw new FastEngineNotSupportedException("Unterminated \\X2\\ escape.");
              var bytes = Hex(width);
              sb.Append(enc.GetChars(bytes, 0, width / 2));
            }
            i += 4;
          } else {
            sb.Append(p21[i]);
            i++;
          }
        }
        return sb.ToString();
      }
    }

    // =====================================================================
    //  Parsed model
    // =====================================================================

    internal struct ObjRec {
      public EntityInfo Info;
      public string GlobalId;
      public string Name;
    }

    internal struct RelRec {
      public int Rank;
      public int Relating;   // relating object / structure / property definition label
      public int Off;        // related labels: Refs[Off .. Off+Count)
      public int Count;
    }

    internal struct PsetRec {
      public string Name;
      public int Off;        // HasProperties labels: Refs[Off .. Off+Count)
      public int Count;
    }

    internal struct PropRec {
      public string Name;
      public string Value;
    }

    private sealed class Chunk {
      public byte* Start;
      public byte* End;
      public int MaxLabel;
      public long Records;

      public readonly List<int> ObjLabels = new();
      public readonly List<ObjRec> Objs = new();
      public readonly List<RelRec> Aggs = new();
      public readonly List<RelRec> Conts = new();
      public readonly List<RelRec> Defs = new();
      public readonly List<int> PsetLabels = new();
      public readonly List<PsetRec> Psets = new();
      public readonly List<int> PropLabels = new();
      public readonly List<PropRec> Props = new();
      public readonly List<int> Refs = new(1 << 16);
    }

    /// <summary>label -> (kind, index) map; flat array when labels are dense enough.</summary>
    internal sealed class LabelIndex {
      public const int KObj = 1, KPset = 2, KProp = 3;
      private readonly int[] _arr;
      private readonly Dictionary<int, int> _dict;

      public LabelIndex(int maxLabel, long records) {
        if (maxLabel <= 4L * records + 1_000_000) _arr = new int[maxLabel + 1];
        else _dict = new Dictionary<int, int>();
      }

      public bool IsArray => _arr != null;

      public void Set(int label, int kind, int idx) {
        var v = (idx << 2) | kind;
        if (_arr != null) _arr[label] = v + 1;
        else _dict[label] = v + 1;
      }

      [MethodImpl(MethodImplOptions.AggressiveInlining)]
      public int Get(int label, int kind) {
        int v;
        if (_arr != null) {
          if ((uint)label >= (uint)_arr.Length) return -1;
          v = _arr[label];
        } else if (!_dict.TryGetValue(label, out v)) return -1;
        if (v == 0) return -1;
        v--;
        return (v & 3) == kind ? v >> 2 : -1;
      }
    }

    internal sealed class ModelData {
      public ObjRec[] Objs;
      public RelRec[] Aggs;
      public RelRec[] Conts;
      public RelRec[] Defs;
      public PsetRec[] Psets;
      public PropRec[] Props;
      public int[] Refs;
      public LabelIndex Index;

      public ReadOnlySpan<int> RefsOf(in RelRec r) => Refs.AsSpan(r.Off, r.Count);
      public ReadOnlySpan<int> RefsOf(in PsetRec p) => Refs.AsSpan(p.Off, p.Count);
      public int ProjectIdx = -1;

      public static ModelData Load(SchemaInfo schema, byte* dataStart, byte* end, int threads) {
        var chunks = Split(dataStart, end, Math.Max(1, threads * 4));

        var swp = System.Diagnostics.Stopwatch.StartNew();
        Parallel.ForEach(chunks, new ParallelOptions { MaxDegreeOfParallelism = threads },
          c => ParseChunk(schema, c));
        if (Environment.GetEnvironmentVariable("XEOKIT_TIMING") == "1")
          Console.WriteLine($"  chunks     {swp.ElapsedMilliseconds,6} ms ({chunks.Count} chunks, GC {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}, pause {GC.GetTotalPauseDuration().TotalMilliseconds:F0} ms)");

        // Merge in file order.
        var m = new ModelData();
        var maxLabel = chunks.Max(c => c.MaxLabel);
        var records = chunks.Sum(c => c.Records);
        m.Index = new LabelIndex(maxLabel, records);

        var objOff = new int[chunks.Count]; var psetOff = new int[chunks.Count]; var propOff = new int[chunks.Count];
        var refOff = new int[chunks.Count];
        int no = 0, np = 0, nq = 0;
        long nr = 0;
        for (var i = 0; i < chunks.Count; i++) {
          objOff[i] = no; no += chunks[i].Objs.Count;
          psetOff[i] = np; np += chunks[i].Psets.Count;
          propOff[i] = nq; nq += chunks[i].Props.Count;
          refOff[i] = (int)nr; nr += chunks[i].Refs.Count;
        }
        if (nr > int.MaxValue) throw new FastEngineNotSupportedException("Too many references.");
        m.Objs = new ObjRec[no];
        m.Psets = new PsetRec[np];
        m.Props = new PropRec[nq];
        m.Refs = new int[nr];

        // Pool offsets become global.
        foreach (var (c, i) in chunks.Select((c, i) => (c, i))) {
          var d = refOff[i];
          if (d == 0) continue;
          var aggs = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Aggs);
          for (var k = 0; k < aggs.Length; k++) aggs[k].Off += d;
          var conts = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Conts);
          for (var k = 0; k < conts.Length; k++) conts[k].Off += d;
          var defs = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Defs);
          for (var k = 0; k < defs.Length; k++) defs[k].Off += d;
          var psets = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(c.Psets);
          for (var k = 0; k < psets.Length; k++) psets[k].Off += d;
        }

        void Fill(Chunk c, int i, bool setIndex) {
          c.Objs.CopyTo(m.Objs, objOff[i]);
          c.Psets.CopyTo(m.Psets, psetOff[i]);
          c.Props.CopyTo(m.Props, propOff[i]);
          c.Refs.CopyTo(m.Refs, refOff[i]);
          if (!setIndex) return;
          for (var k = 0; k < c.ObjLabels.Count; k++) m.Index.Set(c.ObjLabels[k], LabelIndex.KObj, objOff[i] + k);
          for (var k = 0; k < c.PsetLabels.Count; k++) m.Index.Set(c.PsetLabels[k], LabelIndex.KPset, psetOff[i] + k);
          for (var k = 0; k < c.PropLabels.Count; k++) m.Index.Set(c.PropLabels[k], LabelIndex.KProp, propOff[i] + k);
        }

        if (m.Index.IsArray) {
          Parallel.For(0, chunks.Count, new ParallelOptions { MaxDegreeOfParallelism = threads },
            i => Fill(chunks[i], i, true));
        } else {
          for (var i = 0; i < chunks.Count; i++) Fill(chunks[i], i, true);
        }

        m.Aggs = chunks.SelectMany(c => c.Aggs).ToArray();
        m.Conts = chunks.SelectMany(c => c.Conts).ToArray();
        m.Defs = chunks.SelectMany(c => c.Defs).ToArray();

        // FirstOrDefault<IIfcProject>: lowest rank type, first in file order.
        var bestRank = int.MaxValue;
        for (var i = 0; i < m.Objs.Length; i++) {
          var info = m.Objs[i].Info;
          if (info.IsProject && info.Rank < bestRank) { bestRank = info.Rank; m.ProjectIdx = i; }
        }
        if (m.ProjectIdx < 0) throw new FastEngineNotSupportedException("No IfcProject found.");
        return m;
      }

      private static List<Chunk> Split(byte* start, byte* end, int count) {
        var chunks = new List<Chunk>();
        var size = (end - start) / count;
        var cur = start;
        for (var i = 1; i < count && size > 1 << 16; i++) {
          var target = start + size * i;
          if (target <= cur) continue;
          var b = FindRecordStart(target, end);
          if (b == null || b <= cur) continue;
          chunks.Add(new Chunk { Start = cur, End = b });
          cur = b;
        }
        chunks.Add(new Chunk { Start = cur, End = end });
        return chunks;
      }

      /// <summary>Finds a '#' that starts a line right after a ';' terminated record.</summary>
      private static byte* FindRecordStart(byte* p, byte* end) {
        while (p < end) {
          var i = new ReadOnlySpan<byte>(p, (int)Math.Min(end - p, int.MaxValue)).IndexOf((byte)'\n');
          if (i < 0) return null;
          var nl = p + i;
          p = nl + 1;
          if (p >= end || *p != '#') continue;
          var q = nl - 1;
          while (q > p - 1 - 4096 && (*q == '\r' || *q == ' ' || *q == '\t')) q--;
          if (*q == ';') return p;
        }
        return null;
      }

      private static void ParseChunk(SchemaInfo schema, Chunk c) {
        var r = new Reader(c.Start, c.End);
        var pool = c.Refs;
        var cache = new StringCache();
        var numbers = new StringCache();
        var entities = schema.Entities;

        while (true) {
          r.Ws();
          if (r.P >= c.End) break;
          if (*r.P != '#') {
            // ENDSEC / END-ISO-10303-21: end of data.
            break;
          }
          var label = r.Label();
          if (label > c.MaxLabel) c.MaxLabel = label;
          c.Records++;
          r.Expect((byte)'=');
          r.Ws();
          if (r.P < c.End && *r.P == '(') { r.SkipToRecordEnd(); continue; } // complex instance

          var nameStart = r.P;
          while (r.P < c.End) {
            var ch = *r.P;
            if ((ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '_') r.P++;
            else break;
          }
          var info = entities.Get(nameStart, (int)(r.P - nameStart));
          if (info == null) { r.SkipToRecordEnd(); continue; }

          r.Expect((byte)'(');
          switch (info.Kind) {
            case Kind.Object: {
              r.Ws();
              var gid = r.ReadStringOrNull(null);
              r.Comma();
              r.SkipValue(); r.Comma();                 // OwnerHistory
              var name = r.ReadStringOrNull(cache);
              c.ObjLabels.Add(label);
              c.Objs.Add(new ObjRec { Info = info, GlobalId = gid, Name = name });
              break;
            }
            case Kind.RelAggregates: {
              r.SkipAttributes(4);
              var relating = r.RefOrZero(); r.Comma();
              r.RefList(pool, out var off, out var cnt);
              c.Aggs.Add(new RelRec { Rank = info.Rank, Relating = relating, Off = off, Count = cnt });
              break;
            }
            case Kind.RelContained: {
              r.SkipAttributes(4);
              r.RefList(pool, out var off, out var cnt); r.Comma();
              var relating = r.RefOrZero();
              c.Conts.Add(new RelRec { Rank = info.Rank, Relating = relating, Off = off, Count = cnt });
              break;
            }
            case Kind.RelDefinesByProperties: {
              r.SkipAttributes(4);
              r.RefList(pool, out var off, out var cnt); r.Comma();
              var relating = r.RefOrZero();
              c.Defs.Add(new RelRec { Rank = info.Rank, Relating = relating, Off = off, Count = cnt });
              break;
            }
            case Kind.PropertySet: {
              r.SkipAttributes(2);
              var name = r.ReadStringOrNull(cache) ?? ""; r.Comma();
              r.SkipValue(); r.Comma();                 // Description
              r.RefList(pool, out var off, out var cnt);
              c.PsetLabels.Add(label);
              c.Psets.Add(new PsetRec { Name = name, Off = off, Count = cnt });
              break;
            }
            case Kind.PropertySingleValue: {
              var name = r.ReadStringOrNull(cache) ?? ""; r.Comma();
              r.SkipValue(); r.Comma();                 // Description
              var value = ReadNominalValue(ref r, schema, cache, numbers);
              c.PropLabels.Add(label);
              c.Props.Add(new PropRec { Name = name, Value = value });
              break;
            }
          }
          r.SkipToRecordEnd();
        }
      }

      /// <summary>Mirrors <c>NominalValue == null ? "" : NominalValue.Value.ToString()</c>.</summary>
      private static string ReadNominalValue(ref Reader r, SchemaInfo schema, StringCache cache, StringCache numbers) {
        r.Ws();
        if (r.P >= r.End) throw r.Malformed("unexpected end");
        var c = *r.P;
        if (c == '$' || c == '*') { r.P++; return string.Empty; }
        if (!(c >= 'A' && c <= 'Z')) { r.SkipValue(); return string.Empty; }

        var nameStart = r.P;
        while (r.P < r.End && ((*r.P >= 'A' && *r.P <= 'Z') || (*r.P >= '0' && *r.P <= '9') || *r.P == '_')) r.P++;
        var vt = schema.Values.Get(nameStart, (int)(r.P - nameStart));
        r.Ws();
        if (r.P >= r.End || *r.P != '(') { r.SkipValue(); return string.Empty; }
        if (vt == null || vt.Kind == ValueKind.Other) {
          r.SkipList();
          return vt?.OtherText ?? string.Empty;
        }
        r.P++;
        r.Ws();

        string result;
        switch (vt.Kind) {
          case ValueKind.String:
            result = r.ReadStringOrNull(cache) ?? string.Empty;
            break;
          case ValueKind.Real:
          case ValueKind.Integer: {
            var s = r.P;
            while (r.P < r.End && *r.P != ')' && *r.P != ',' && *r.P != ' ' && *r.P != '\r' && *r.P != '\n') r.P++;
            result = numbers.Get(s, (int)(r.P - s), vt.Kind == ValueKind.Integer ? FormatInteger : FormatReal);
            break;
          }
          case ValueKind.Boolean:
          default: {
            // .T. / .F. (IfcBoolean) or .U. (IfcLogical, which crashed the xbim path)
            var s = r.P;
            while (r.P < r.End && *r.P != ')' && *r.P != ',') r.P++;
            var t = new ReadOnlySpan<byte>(s, (int)(r.P - s)).Trim((byte)' ');
            if (t.Length >= 3 && t[0] == '.' && (t[1] == 'T' || t[1] == 't')) result = "True";
            else if (t.Length >= 3 && t[0] == '.' && (t[1] == 'F' || t[1] == 'f')) result = "False";
            else result = string.Empty;
            break;
          }
        }

        r.Ws();
        if (r.P >= r.End || *r.P != ')') throw r.Malformed("typed value");
        r.P++;
        return result;
      }

      private static readonly StringCache.Factory FormatInteger =
        (p, len) => FormatNumber(new ReadOnlySpan<byte>(p, len), true, p);
      private static readonly StringCache.Factory FormatReal =
        (p, len) => FormatNumber(new ReadOnlySpan<byte>(p, len), false, p);

      private static string FormatNumber(ReadOnlySpan<byte> token, bool integer, byte* raw) {
        Span<char> chars = stackalloc char[Math.Min(token.Length, 128)];
        var n = Math.Min(token.Length, chars.Length);
        for (var i = 0; i < n; i++) chars[i] = (char)token[i];
        var text = chars.Slice(0, n);

        if (integer && long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l)) {
          return l.ToString(CultureInfo.InvariantCulture);
        }
        if (text.SequenceEqual("-1.#INF")) return double.NegativeInfinity.ToString(CultureInfo.InvariantCulture);
        if (text.SequenceEqual("1.#INF")) return double.PositiveInfinity.ToString(CultureInfo.InvariantCulture);
        if (text.SequenceEqual("-1.#IND")) return double.NaN.ToString(CultureInfo.InvariantCulture);
        if (double.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) {
          if (integer) return ((long)d).ToString(CultureInfo.InvariantCulture);
          return d.ToString(CultureInfo.InvariantCulture);
        }
        return Encoding.Latin1.GetString(raw, token.Length);
      }
    }

    // =====================================================================
    //  Hierarchy (same traversal as MetaModel.extractHierarchy)
    // =====================================================================

    internal struct Entry {
      public int Obj;
      public int Parent;       // object index whose GlobalId is "parent", -1 = null
      public bool WithPsets;
    }

    /// <summary>Compressed adjacency: for key k, items Items[Start[k]..Start[k+1]).</summary>
    internal sealed class Csr {
      public int[] Start;
      public int[] Items;

      public ReadOnlySpan<int> this[int k] => Items.AsSpan(Start[k], Start[k + 1] - Start[k]);
    }

    internal sealed class Hierarchy {
      private readonly ModelData _m;
      public Csr DefinedBy;     // obj -> rel indexes in m.Defs
      private Csr _decomposedBy; // obj -> rel indexes in m.Aggs
      private Csr _contains;     // obj -> rel indexes in m.Conts
      private List<Entry> _out;

      public Hierarchy(ModelData m) { _m = m; }

      public List<Entry> Build() {
        DefinedBy = Invert(_m.Defs, byRelated: true);
        _decomposedBy = Invert(_m.Aggs, byRelated: false);
        _contains = Invert(_m.Conts, byRelated: false);

        _out = new List<Entry>(_m.Objs.Length + 16);
        Hier(_m.ProjectIdx, -1);
        return _out;
      }

      /// <summary>
      ///   Builds obj -> relationships, ordered as xbim's Where&lt;T&gt; returns
      ///   them: by concrete type rank, then file order.
      /// </summary>
      private Csr Invert(RelRec[] rels, bool byRelated) {
        var n = _m.Objs.Length;
        var order = Enumerable.Range(0, rels.Length).ToArray();
        if (rels.Any(r => r.Rank != 0)) {
          order = order.OrderBy(i => rels[i].Rank).ThenBy(i => i).ToArray();
        }

        var counts = new int[n + 1];
        var last = new int[n];
        Array.Fill(last, -1);

        void Visit(bool fill, int[] pos, int[] items) {
          foreach (var ri in order) {
            ref var rel = ref rels[ri];
            if (byRelated) {
              foreach (var lbl in _m.RefsOf(rel)) {
                var o = _m.Index.Get(lbl, LabelIndex.KObj);
                if (o < 0 || last[o] == ri) continue;  // Contains(this) matches once
                last[o] = ri;
                if (fill) items[pos[o]++] = ri; else counts[o]++;
              }
            } else {
              var o = _m.Index.Get(rel.Relating, LabelIndex.KObj);
              if (o < 0) continue;
              if (fill) items[pos[o]++] = ri; else counts[o]++;
            }
          }
        }

        Visit(false, null, null);
        var start = new int[n + 1];
        for (var i = 0; i < n; i++) start[i + 1] = start[i] + counts[i];
        var items = new int[start[n]];
        var pos = (int[])start.Clone();
        Array.Fill(last, -1);
        Visit(true, pos, items);
        return new Csr { Start = start, Items = items };
      }

      private void Emit(int obj, int parent, bool psets) =>
        _out.Add(new Entry { Obj = obj, Parent = parent, WithPsets = psets });

      private void Hier(int o, int parentIdx) {
        var before = _out.Count;
        var cat = _m.Objs[o].Info.Category;

        if (cat == Category.Element) {
          // Children come from the Related(o, o) below (only once).
          Emit(o, parentIdx, true);
        } else if (cat == Category.Spatial) {
          Emit(o, parentIdx, false);
          foreach (var ri in _contains[o]) {
            foreach (var lbl in _m.RefsOf(_m.Conts[ri])) {
              var e = _m.Index.Get(lbl, LabelIndex.KObj);
              if (e < 0) continue;
              Emit(e, o, true);
              Related(e, e);
            }
          }
        }

        if (_out.Count == before) Emit(o, parentIdx, false);
        Related(o, o);
      }

      private void Related(int o, int parentIdx) {
        foreach (var ri in _decomposedBy[o]) {
          foreach (var lbl in _m.RefsOf(_m.Aggs[ri])) {
            var c = _m.Index.Get(lbl, LabelIndex.KObj);
            if (c < 0) continue;
            Hier(c, parentIdx);
          }
        }
      }
    }

    // =====================================================================
    //  JSON output (byte-identical to the Newtonsoft JsonTextWriter output)
    // =====================================================================

    internal sealed class JsonBuf {
      public byte[] Buf;
      public int Len;

      public JsonBuf(int capacity) { Buf = ArrayPool<byte>.Shared.Rent(capacity); }

      public void Release() {
        if (Buf != null) ArrayPool<byte>.Shared.Return(Buf);
        Buf = null;
      }

      [MethodImpl(MethodImplOptions.AggressiveInlining)]
      private void Ensure(int extra) {
        if (Len + extra <= Buf.Length) return;
        var nb = ArrayPool<byte>.Shared.Rent(Math.Max(Buf.Length * 2, Len + extra));
        Buffer.BlockCopy(Buf, 0, nb, 0, Len);
        ArrayPool<byte>.Shared.Return(Buf);
        Buf = nb;
      }

      public void Raw(ReadOnlySpan<byte> s) {
        Ensure(s.Length);
        s.CopyTo(Buf.AsSpan(Len));
        Len += s.Length;
      }

      [MethodImpl(MethodImplOptions.AggressiveInlining)]
      public void Byte(byte b) {
        Ensure(1);
        Buf[Len++] = b;
      }

      public void Str(string s) {
        if (s == null) { Raw("null"u8); return; }
        Ensure(s.Length * 6 + 2);
        var buf = Buf;
        var len = Len;
        buf[len++] = (byte)'"';
        for (var i = 0; i < s.Length; i++) {
          var c = s[i];
          if (c < 0x80) {
            if (c >= 0x20 && c != '"' && c != '\\') { buf[len++] = (byte)c; continue; }
            buf[len++] = (byte)'\\';
            switch (c) {
              case '"': buf[len++] = (byte)'"'; break;
              case '\\': buf[len++] = (byte)'\\'; break;
              case '\n': buf[len++] = (byte)'n'; break;
              case '\r': buf[len++] = (byte)'r'; break;
              case '\t': buf[len++] = (byte)'t'; break;
              case '\f': buf[len++] = (byte)'f'; break;
              case '\b': buf[len++] = (byte)'b'; break;
              default: len = Unicode(buf, len, c); break;
            }
            continue;
          }
          if (c == '\u0085' || c == '\u2028' || c == '\u2029') {
            buf[len++] = (byte)'\\';
            len = Unicode(buf, len, c);
            continue;
          }
          if (c < 0x800) {
            buf[len++] = (byte)(0xC0 | (c >> 6));
            buf[len++] = (byte)(0x80 | (c & 0x3F));
          } else if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) {
            var cp = char.ConvertToUtf32(c, s[i + 1]);
            i++;
            buf[len++] = (byte)(0xF0 | (cp >> 18));
            buf[len++] = (byte)(0x80 | ((cp >> 12) & 0x3F));
            buf[len++] = (byte)(0x80 | ((cp >> 6) & 0x3F));
            buf[len++] = (byte)(0x80 | (cp & 0x3F));
          } else if (char.IsSurrogate(c)) {
            buf[len++] = 0xEF; buf[len++] = 0xBF; buf[len++] = 0xBD; // U+FFFD, as UTF8Encoding does
          } else {
            buf[len++] = (byte)(0xE0 | (c >> 12));
            buf[len++] = (byte)(0x80 | ((c >> 6) & 0x3F));
            buf[len++] = (byte)(0x80 | (c & 0x3F));
          }
        }
        buf[len++] = (byte)'"';
        Len = len;
      }

      private static int Unicode(byte[] buf, int len, char c) {
        buf[len++] = (byte)'u';
        for (var shift = 12; shift >= 0; shift -= 4) {
          var d = (c >> shift) & 0xF;
          buf[len++] = (byte)(d <= 9 ? '0' + d : 'a' + d - 10);
        }
        return len;
      }
    }

    internal static class JsonOutput {
      public static void Write(
        string jsonPath, StepHeader header, SchemaInfo schema, ModelData m,
        Hierarchy tree, List<Entry> entries, int threads) {

        var project = m.Objs[m.ProjectIdx];

        using var fs = new FileStream(jsonPath, FileMode.Create, FileAccess.Write, FileShare.None,
          1 << 20, FileOptions.SequentialScan);

        var head = new JsonBuf(4096);
        head.Raw("{\"id\":"u8); head.Str(project.Name);
        head.Raw(",\"projectId\":"u8); head.Str(project.GlobalId);
        head.Raw(",\"author\":"u8); head.Str(header.Author);
        head.Raw(",\"createdAt\":"u8); head.Str(header.TimeStamp);
        head.Raw(",\"schema\":"u8); head.Str(schema.SchemaText);
        head.Raw(",\"creatingApplication\":"u8); head.Str(header.OriginatingSystem);
        head.Raw(",\"metaObjects\":["u8);
        fs.Write(head.Buf, 0, head.Len);
        head.Release();

        // Render blocks in parallel, write them in order. A bounded window
        // keeps memory flat regardless of the model size.
        const int blockSize = 2048;
        var blocks = (entries.Count + blockSize - 1) / blockSize;
        var window = Math.Max(threads * 4, 8);
        var opts = new ParallelOptions { MaxDegreeOfParallelism = threads };
        Task pendingWrite = Task.CompletedTask;
        JsonBuf[] writing = null;

        for (var w = 0; w < blocks; w += window) {
          var count = Math.Min(window, blocks - w);
          var current = new JsonBuf[count];
          Parallel.For(0, count, opts, k => {
            var b = w + k;
            var buf = new JsonBuf(256 * 1024);
            var from = b * blockSize;
            var to = Math.Min(entries.Count, from + blockSize);
            for (var i = from; i < to; i++) {
              if (i > 0) buf.Byte((byte)',');
              RenderObject(buf, m, tree, entries[i]);
            }
            current[k] = buf;
          });

          pendingWrite.Wait();
          if (writing != null) foreach (var b in writing) b.Release();
          writing = current;
          pendingWrite = Task.Run(() => { foreach (var b in current) fs.Write(b.Buf, 0, b.Len); });
        }
        pendingWrite.Wait();
        if (writing != null) foreach (var b in writing) b.Release();

        fs.Write("]}"u8);
      }

      private static void RenderObject(JsonBuf b, ModelData m, Hierarchy tree, Entry e) {
        ref var o = ref m.Objs[e.Obj];
        b.Raw("{\"id\":"u8); b.Str(o.GlobalId);
        b.Raw(",\"name\":"u8); b.Str(o.Name);
        b.Raw(",\"type\":"u8); b.Str(o.Info.TypeName);
        b.Raw(",\"parent\":"u8); b.Str(e.Parent < 0 ? null : m.Objs[e.Parent].GlobalId);

        if (e.WithPsets) {
          var rels = tree.DefinedBy[e.Obj];
          if (!rels.IsEmpty) {
            // Distinct property sets by name, first one wins (as in CreateMetaObject).
            Span<int> picked = rels.Length <= 64 ? stackalloc int[rels.Length] : new int[rels.Length];
            var n = 0;
            foreach (var ri in rels) {
              var ps = m.Index.Get(m.Defs[ri].Relating, LabelIndex.KPset);
              if (ps < 0) continue;
              var name = m.Psets[ps].Name;
              var dup = false;
              for (var k = 0; k < n; k++) {
                if (string.Equals(m.Psets[picked[k]].Name, name, StringComparison.Ordinal)) { dup = true; break; }
              }
              if (!dup) picked[n++] = ps;
            }

            if (n > 0) {
              b.Raw(",\"propertySets\":["u8);
              for (var k = 0; k < n; k++) {
                ref var pset = ref m.Psets[picked[k]];
                if (k > 0) b.Byte((byte)',');
                b.Raw("{\"name\":"u8); b.Str(pset.Name);
                b.Raw(",\"properties\":["u8);
                var first = true;
                foreach (var pl in m.RefsOf(pset)) {
                  var pi = m.Index.Get(pl, LabelIndex.KProp);
                  if (pi < 0) continue;
                  if (!first) b.Byte((byte)',');
                  first = false;
                  b.Raw("{\"name\":"u8); b.Str(m.Props[pi].Name);
                  b.Raw(",\"value\":"u8); b.Str(m.Props[pi].Value);
                  b.Byte((byte)'}');
                }
                b.Raw("]}"u8);
              }
              b.Byte((byte)']');
            }
          }
        }
        b.Byte((byte)'}');
      }
    }
  }
}
