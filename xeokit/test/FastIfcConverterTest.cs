using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using System.Text;
using Newtonsoft.Json;
using NUnit.Framework;
using XeokitMetadata;

namespace test {
  /// <summary>
  ///   The fast engine must produce exactly what the xbim + Newtonsoft path produces.
  /// </summary>
  public class FastIfcConverterTest {

    [TestCase(@"resources/unitTestCase.ifc")]
    [TestCase(@"resources/decomposedElement.ifc")]
    public void fastEngineMatchesXbimEngine(string ifcPath) {
      var (fast, xbim) = ConvertBoth(ifcPath);
      Assert.AreEqual(xbim, fast);
    }

    /// <summary>
    ///   A building element with parts (IfcStair -> 2 x IfcStairFlight) used to
    ///   have its parts written twice.
    /// </summary>
    [Test]
    public void decomposedElementPartsAreWrittenOnce() {
      var (fast, _) = ConvertBoth(@"resources/decomposedElement.ifc");
      var objects = JObject.Parse(Encoding.UTF8.GetString(fast))["metaObjects"]!;

      var ids = objects.Select(o => (string)o["id"]).ToList();
      CollectionAssert.AllItemsAreUnique(ids);
      Assert.AreEqual(7, ids.Count); // project, site, building, storey, stair, 2 flights

      var flight = objects.First(o => (string)o["id"] == "0bbbbbbbbbbbbbbbbbbbb2");
      Assert.AreEqual("0bbbbbbbbbbbbbbbbbbbb1", (string)flight["parent"]);
      var props = flight["propertySets"]![0]!["properties"]!;
      Assert.AreEqual("1.2", (string)props[0]!["value"]);
      Assert.AreEqual("M\u00e3 b\u1eadc", (string)props[1]!["value"]); // \X2\ escapes decoded
    }

    private static (byte[] fast, byte[] xbim) ConvertBoth(string ifcPath) {
      var dir = Path.Combine(Path.GetTempPath(), "xeokit-fast-test-" + Guid.NewGuid().ToString("N"));
      Directory.CreateDirectory(dir);
      try {
        var fast = Path.Combine(dir, "fast.json");
        var xbim = Path.Combine(dir, "xbim.json");

        FastIfcConverter.Convert(ifcPath, fast);
        MetaModel.fromIfc(ifcPath).toJsonStreaming(xbim);

        return (File.ReadAllBytes(fast), File.ReadAllBytes(xbim));
      } finally {
        Directory.Delete(dir, true);
      }
    }

    [Test]
    public void jsonEscapingMatchesNewtonsoft() {
      // Every UTF-16 code unit, plus a valid surrogate pair and lone surrogates.
      var sb = new StringBuilder();
      for (var c = 0; c <= 0xFFFF; c++) {
        if (char.IsSurrogate((char)c)) continue;
        sb.Append((char)c);
      }
      sb.Append("\uD83D\uDE00 \uD800 x \uDC00");
      var text = sb.ToString();

      string expected;
      using (var ms = new MemoryStream()) {
        using (var sw = new StreamWriter(ms, new UTF8Encoding(false), 1024, true))
        using (var w = new JsonTextWriter(sw)) {
          w.WriteValue(text);
        }
        expected = Convert.ToBase64String(ms.ToArray());
      }

      var buf = new FastIfcConverter.JsonBuf(16);
      buf.Str(text);
      var actual = Convert.ToBase64String(buf.Buf, 0, buf.Len);
      buf.Release();

      Assert.AreEqual(expected, actual);
    }
  }
}
