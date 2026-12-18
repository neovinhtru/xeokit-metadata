using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using Xbim.Ifc;
using Xbim.Ifc4.Interfaces;
using Xbim.Ifc4x3.ProductExtension;

namespace XeokitMetadata {

  /// <summary>
  ///   Strongly-typed property within a property set, replaces ExpandoObject.
  /// </summary>
  public class PropertyOutput {
    [JsonProperty("name")]
    public string Name { get; set; }

    [JsonProperty("value")]
    public string Value { get; set; }
  }

  /// <summary>
  ///   Strongly-typed property set, replaces ExpandoObject.
  /// </summary>
  public class PropertySetOutput {
    [JsonProperty("name")]
    public string Name { get; set; }

    [JsonProperty("properties")]
    public List<PropertyOutput> Properties { get; set; } = new();
  }

  /// <summary>
  ///   The MetaObject is used to serialise the building elements within the IFC
  ///   model. It is a representation of a single element (e.g. IfcProject,
  ///   IfcStorey, IfcWindow, etc.).
  /// </summary>
  public class MetaObject {
    [JsonProperty("id")]
    public string id;

    [JsonProperty("name")]
    public string name;

    [JsonProperty("type")]
    public string type;

    [JsonProperty("parent")]
    public string parent;

    [JsonProperty("propertySets", NullValueHandling = NullValueHandling.Ignore)]
    public List<PropertySetOutput> propertySets { get; set; }
  }

  /// <summary>
  ///   The MetaModel is used to serialise the building elements within the IFC
  ///   model. It is the representation of the complete JSON version of the
  ///   structure.
  /// </summary>
  public struct MetaModel {
    /// <summary>
    ///   Initializes `MetaModel` instance.
    /// </summary>
    /// <param name="id"></param>
    /// <param name="projectId"></param>
    /// <param name="author"></param>
    /// <param name="createdAt"></param>
    /// <param name="schema"></param>
    /// <param name="creatingApplication"></param>
    public void init(
      string id,
      string projectId,
      string author,
      string createdAt,
      string schema,
      string creatingApplication){
      this.id = id;
      this.projectId = projectId;
      this.author = author;
      this.createdAt = createdAt;
      this.schema = schema;
      this.creatingApplication = creatingApplication;
    }
    
    /// <summary>
    ///   The Id field is populated with the name of the project.
    /// </summary>
    public string id;

    /// <summary>
    ///   The GlobalId of the project.
    /// </summary>
    public string projectId;

    /// <summary>
    ///   The author of the project.
    /// </summary>
    public string author;

    /// <summary>
    ///   The creation date of the project.
    /// </summary>
    public string createdAt;

    /// <summary>
    ///   The schema of the ifc model.
    /// </summary>
    public string schema;
    
    /// <summary>
    ///   The application with which the model was created.
    /// </summary>
    public string creatingApplication;

    /// <summary>
    ///   A list of all building elements as MetaObjects within the project.
    /// </summary>
    public List<MetaObject> metaObjects;
    
    /// <summary>
    ///   The convenience initialiser creates and returns an instance of the
    ///   MetaModel by parsing the IFC at the provided path.
    /// </summary>
    /// <param name="ifcPath">A string path of the IFC path.</param>
    /// <returns>Returns the complete MetaModel of the IFC.</returns>
    public static MetaModel fromIfc(string ifcPath) {
      using (var model = IfcStore.Open(ifcPath)) {
        // Without the inverse cache every IsDefinedBy / IsDecomposedBy /
        // ContainsElements call scans all relationship instances (O(N^2)):
        // a 450 MB file took well over 15 minutes instead of ~1.
        using var inverseCache = model.BeginInverseCaching();
        var project = model.Instances.FirstOrDefault<IIfcProject>();
        var header = model.Header;
        
        var metaModel = new MetaModel();
        metaModel.init(
          project.Name,
          project.GlobalId,
          getAuthor(header.FileName.AuthorName),
          header.TimeStamp,
          header.SchemaVersion,
          header.CreatingApplication);

        metaModel.metaObjects = extractHierarchy(project);
        return metaModel;
      }
    }

    /// <summary>
    ///   Method returns the names of authors in one string,
    ///   separated by ";".
    /// </summary>
    /// <param name="authors">List of authors.</param>
    /// <returns>Authors names.</returns>
    private static string getAuthor(IList<string> authors){
      return string.Join(";", authors);
    }

    /// <summary>
    ///   The method selects all IIfcSpatialStructureElement-s recursively and
    ///   creates MetaObject of them.
    /// </summary>
    /// <param name="objectDefinition">
    ///   Accepts an IIfcObjectDefinition parameter, which related elements are
    ///   then iterated in search for additional structure elements.
    /// </param>
    /// <returns>
    ///   Returns a flattened list of all MetaObject-s related to the provided
    ///   IIfcObjectDefinition.
    /// </returns>
    private static List<MetaObject> extractHierarchy(
      IIfcObjectDefinition objectDefinition, 
      string parentId=null) {
        var metaObjects = new List<MetaObject>();
        var parentObject = new MetaObject {
          id = objectDefinition.GlobalId,
          name = objectDefinition.Name,
          type = objectDefinition.GetType().Name,
          parent = parentId
        };

        switch (objectDefinition)
        {
          case IfcBuiltElement spatialBuiltElement:
          {
            if (spatialBuiltElement != null)
            {
              var propertySets = spatialBuiltElement.IsDefinedBy
                .Where(r => r.RelatingPropertyDefinition is IIfcPropertySet)
                .Select(r => r.RelatingPropertyDefinition as IIfcPropertySet);

              var mo = CreateMetaObject(spatialBuiltElement, propertySets, parentId);
              metaObjects.Add(mo);
            }
            break;
          }
          case IIfcSpatialStructureElement spatialElement:
          {
            if (spatialElement != null)
            {
              metaObjects.Add(parentObject);

              var containedElements = spatialElement
                .ContainsElements
                .SelectMany(rel => rel.RelatedElements);

              foreach (var element in containedElements)
              {
                var propertySets = element.IsDefinedBy
                  .Where(r => r.RelatingPropertyDefinition is IIfcPropertySet)
                  .Select(x => x.RelatingPropertyDefinition)
                  .Cast<IIfcPropertySet>();

                var mo = CreateMetaObject(element, propertySets, spatialElement.GlobalId);
                metaObjects.Add(mo);
                extractRelatedObjects(element, ref metaObjects, mo.id);
              }
            }
            break;
          }
          case IIfcBuildingElement buildingElement:
          {
            if (buildingElement != null)
            {
              var propertySets = buildingElement.IsDefinedBy
                .Where(r => r.RelatingPropertyDefinition is IIfcPropertySet)
                .Select(x => x.RelatingPropertyDefinition)
                .Cast<IIfcPropertySet>();

              var mo = CreateMetaObject(buildingElement, propertySets, parentId);
              metaObjects.Add(mo);
            }
            break;
          }
        }

        if (metaObjects.Count == 0)
        {
          metaObjects.Add(parentObject);
        }
        // Children of the object itself. For building elements this is the
        // only place they are added (they used to be added here AND inside the
        // switch, which wrote every decomposed part twice).
        extractRelatedObjects(objectDefinition, ref metaObjects, parentObject.id);
        return metaObjects;
    }

    private static MetaObject CreateMetaObject(
      IIfcObjectDefinition element,
      IEnumerable<IIfcPropertySet> propertySets,
      string parentId)
    {
      var propSetNames = new HashSet<string>();
      var retVal = new List<PropertySetOutput>();

      foreach (var propSet in propertySets)
      {
        var psetName = propSet.Name.ToString();
        if (!propSetNames.Add(psetName)) continue;

        var pSetOutput = new PropertySetOutput { Name = psetName };

        foreach (var property in propSet.HasProperties)
        {
          if (property is IIfcPropertySingleValue propSingleValue)
          {
            pSetOutput.Properties.Add(new PropertyOutput {
              Name = propSingleValue.Name.Value.ToString(),
              Value = propSingleValue.NominalValue == null
                ? string.Empty
                : propSingleValue.NominalValue.Value.ToString()
            });
          }
        }
        retVal.Add(pSetOutput);
      }

      return new MetaObject
      {
        id = element.GlobalId,
        name = element.Name,
        type = element.GetType().Name,
        parent = parentId,
        propertySets = retVal.Count > 0 ? retVal : null
      };
    }

    /// <summary>
    ///   Method extracts related objects hierarchy,
    /// then add children to metaObjects.
    /// </summary>
    /// <param name="objectDefinition">
    ///  Accepts an IIfcObjectDefinition parameter, which related elements are
    ///  then iterated in search for additional structure elements.
    /// </param>
    /// <param name="metaObjects">Reference of 'MetaObject' list</param>
    /// <param name="parentObjId">Id of parent object.</param>
    private static void extractRelatedObjects(
      IIfcObjectDefinition objectDefinition,
      ref List<MetaObject> metaObjects,
      string parentObjId){

      var relatedObjects = objectDefinition
        .IsDecomposedBy
        .SelectMany(r => r.RelatedObjects);

      foreach (var item in relatedObjects) {
        var children = extractHierarchy(item, parentObjId);
        metaObjects.AddRange(children);
      }
    }

    /// <summary>
    ///   The async method serialises the MetaModel object to a JSON string,
    ///   then writes it out to the provided path.
    ///
    ///   During the serialisation, all property names are turned into lower
    ///   camel case.
    /// </summary>
    /// <param name="jsonPath">
    ///   The path of the output JSON file.
    /// </param>
    public void toJson(string jsonPath) {
      using (var outputFile = new StreamWriter(jsonPath)) {
        outputFile.Write(serialize());
      }
    }

    /// <summary>
    ///   Streams the MetaModel directly to a JSON file using JsonTextWriter,
    ///   avoiding the need to hold the entire JSON string in memory.
    ///   For large models this can save 100-200+ MB of RAM compared to toJson().
    /// </summary>
    public void toJsonStreaming(string jsonPath) {
      using var file = File.CreateText(jsonPath);
      using var writer = new JsonTextWriter(file);
      writer.Formatting = Formatting.None;

      writer.WriteStartObject();

      writer.WritePropertyName("id");
      writer.WriteValue(this.id);
      writer.WritePropertyName("projectId");
      writer.WriteValue(this.projectId);
      writer.WritePropertyName("author");
      writer.WriteValue(this.author);
      writer.WritePropertyName("createdAt");
      writer.WriteValue(this.createdAt);
      writer.WritePropertyName("schema");
      writer.WriteValue(this.schema);
      writer.WritePropertyName("creatingApplication");
      writer.WriteValue(this.creatingApplication);

      writer.WritePropertyName("metaObjects");
      writer.WriteStartArray();

      if (this.metaObjects != null) {
        foreach (var obj in this.metaObjects) {
          writer.WriteStartObject();

          writer.WritePropertyName("id");
          writer.WriteValue(obj.id);
          writer.WritePropertyName("name");
          writer.WriteValue(obj.name);
          writer.WritePropertyName("type");
          writer.WriteValue(obj.type);
          writer.WritePropertyName("parent");
          writer.WriteValue(obj.parent);

          if (obj.propertySets != null && obj.propertySets.Count > 0) {
            writer.WritePropertyName("propertySets");
            writer.WriteStartArray();

            foreach (var pset in obj.propertySets) {
              writer.WriteStartObject();
              writer.WritePropertyName("name");
              writer.WriteValue(pset.Name);

              writer.WritePropertyName("properties");
              writer.WriteStartArray();

              foreach (var prop in pset.Properties) {
                writer.WriteStartObject();
                writer.WritePropertyName("name");
                writer.WriteValue(prop.Name);
                writer.WritePropertyName("value");
                writer.WriteValue(prop.Value);
                writer.WriteEndObject();
              }

              writer.WriteEndArray();
              writer.WriteEndObject();
            }

            writer.WriteEndArray();
          }

          writer.WriteEndObject();
        }
      }

      writer.WriteEndArray();
      writer.WriteEndObject();
    }

    /// <summary>
    ///   The method serialises the MetaModel object to a JSON string.
    /// </summary>
    /// <returns>Returns the serialized JSON string.</returns>
    public string serialize(){
      var contractResolver = new DefaultContractResolver {
        NamingStrategy = new CamelCaseNamingStrategy()
      };

      var settings = new JsonSerializerSettings {
        ContractResolver = contractResolver,
        Formatting = Formatting.None
      };

      return JsonConvert.SerializeObject(this, settings);
    }
  }
}