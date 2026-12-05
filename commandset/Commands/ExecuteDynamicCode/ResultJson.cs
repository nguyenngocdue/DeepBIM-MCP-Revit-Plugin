using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using RevitMCPCommandSet.Utils;

namespace RevitMCPCommandSet.Commands.ExecuteDynamicCode
{
    /// <summary>
    /// Turns whatever a snippet returns into JSON, writing Revit objects as small summaries.
    /// </summary>
    public static class ResultJson
    {
        private const int MaxChars = 1_000_000;
        private const int PreviewChars = 100_000;

        public static JToken ToToken(object value)
        {
            if (value == null) return JValue.CreateNull();

            // A fresh resolver per call keeps Newtonsoft's contract cache from pinning
            // the snippet's collectible assembly (anonymous types live there).
            var serializer = JsonSerializer.Create(new JsonSerializerSettings
            {
                ContractResolver = new DefaultContractResolver(),
                ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
                Converters = { new RevitObjectConverter() },
                Error = (_, e) => e.ErrorContext.Handled = true,
            });

            var token = JToken.FromObject(value, serializer);
            var text = token.ToString(Formatting.None);
            if (text.Length <= MaxChars) return token;

            return new JObject
            {
                ["truncated"] = true,
                ["length"] = text.Length,
                ["preview"] = text.Substring(0, PreviewChars),
            };
        }

        public static string Describe(object value)
        {
            if (value == null) return "null";
            if (value is string s) return s;
            try
            {
                return ToToken(value).ToString(Formatting.None);
            }
            catch (Exception)
            {
                return value.ToString();
            }
        }

        private sealed class RevitObjectConverter : JsonConverter
        {
            private const int MaxItems = 10_000;

            public override bool CanRead => false;

            public override bool CanConvert(Type t) =>
                typeof(ElementId).IsAssignableFrom(t) ||
                typeof(Element).IsAssignableFrom(t) ||
                typeof(Parameter).IsAssignableFrom(t) ||
                typeof(XYZ).IsAssignableFrom(t) ||
                typeof(UV).IsAssignableFrom(t) ||
                typeof(Curve).IsAssignableFrom(t) ||
                typeof(Document).IsAssignableFrom(t) ||
                typeof(APIObject).IsAssignableFrom(t);

            public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer) =>
                throw new NotSupportedException();

            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
            {
                Summarize(value).WriteTo(writer);
            }

            private static JToken Summarize(object value)
            {
                switch (value)
                {
                    case ElementId id:
                        return id.GetValue();
                    case XYZ p:
                        return new JObject { ["x"] = p.X, ["y"] = p.Y, ["z"] = p.Z };
                    case UV uv:
                        return new JObject { ["u"] = uv.U, ["v"] = uv.V };
                    case Parameter p:
                        return new JObject
                        {
                            ["name"] = p.Definition?.Name,
                            ["value"] = p.HasValue ? (p.AsValueString() ?? p.AsString()) : null,
                            ["storageType"] = p.StorageType.ToString(),
                        };
                    case Element e:
                        return new JObject
                        {
                            ["id"] = e.Id.GetValue(),
                            ["name"] = SafeName(e),
                            ["category"] = e.Category?.Name,
                            ["class"] = e.GetType().Name,
                        };
                    case Curve c when c.IsBound:
                        return new JObject
                        {
                            ["class"] = c.GetType().Name,
                            ["start"] = Summarize(c.GetEndPoint(0)),
                            ["end"] = Summarize(c.GetEndPoint(1)),
                            ["length"] = c.Length,
                        };
                    case Document d:
                        return new JObject { ["title"] = d.Title, ["path"] = d.PathName };
                    case System.Collections.IEnumerable items:
                        return new JArray(items.Cast<object>().Take(MaxItems).Select(o =>
                            o == null ? JValue.CreateNull()
                            : o is APIObject || o is Element || o is ElementId ? Summarize(o)
                            : JToken.FromObject(o)));
                    default:
                        return value.ToString();
                }
            }

            private static string SafeName(Element e)
            {
                try
                {
                    return e.Name;
                }
                catch (Exception)
                {
                    return null;
                }
            }
        }
    }
}
