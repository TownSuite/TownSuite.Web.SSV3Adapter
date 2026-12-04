using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using Microsoft.AspNetCore.Mvc.TagHelpers;
using System.Text.Json.Nodes;
using Newtonsoft.Json;
using Microsoft.OpenApi;

namespace TownSuite.Web.SSV3Adapter;

internal class Swagger
{
    // Keyed by a per-configuration signature so two swagger endpoints in the same process
    // (different routes/assemblies/metadata) never serve each other's generated document.
    private static readonly ConcurrentDictionary<string, string> JsonCache = new();
    private readonly string _description;
    private readonly ServiceStackV3AdapterOptions _options;
    private readonly SsHelper _ssHelper;
    private readonly string _title;
    private readonly string _version;
    private AssemblyBuilder ab;
    private AssemblyName aName;
    private ModuleBuilder mb;
    private TypeBuilder tb;


    private Type type;

    public Swagger(ServiceStackV3AdapterOptions options,
        IServiceProvider serviceProvider, string description,
        string title, string version)
    {
        _options = options;
        _ssHelper = new SsHelper(options, serviceProvider);
        _description = description;
        _title = title;
        _version = version;
    }

    public async Task<(int statusCode, string json)> Generate(string host)
    {
        // Cache is only consulted in non-DEBUG builds; only populate it there too so DEBUG/test
        // runs don't accumulate entries that are never read.
#if !DEBUG
        var cacheKey = $"{SsHelper.GetOptionsSignature(_options)}|{_options.SwaggerPath}|{_title}|{_version}|{_description}";
        if (JsonCache.TryGetValue(cacheKey, out var cached) && !string.IsNullOrWhiteSpace(cached))
            return (200, cached);
#endif
        var json = await PreGenerateJson(host);
#if !DEBUG
        JsonCache[cacheKey] = json;
#endif

        return (200, json ?? "");
    }

    /// <summary>
    ///     Used to pre
    /// </summary>
    private async Task<string> PreGenerateJson(string host)
    {
        var serviceInfo = _ssHelper.GetAllServices();
    //    var sortedServiceInfo =
    //        serviceInfo.ToImmutableSortedDictionary(t => t.Key.Name, t => t.Value);
        
    // Create a new empty ImmutableSortedDictionary
    var sortedServiceInfo = ImmutableSortedDictionary<string, (Type Service, MethodInfo Method, Type DtoType)>.Empty;

    foreach (var service in serviceInfo)
    {
        // Check if the key already exists in the dictionary
        if (!sortedServiceInfo.ContainsKey(service.Key.Name))
        {
            // If the key does not exist, add the new element
            sortedServiceInfo = sortedServiceInfo.Add(service.Key.Name, service.Value);
        }
        else
        {
            // FIXME: add logging
            // If the key exists, decide whether to update the existing value or ignore the new one
            // To update the existing value, uncomment the following line:
            // sortedServiceInfo = sortedServiceInfo.SetItem(service.Key.Name, service.Value);
        }
    }
    
        var swaggerDoc = new OpenApiDocument();
        swaggerDoc.Info = new OpenApiInfo()
        {
            Title = _title,
            Version = _version,
            Description = _description
        };
        swaggerDoc.Components = new OpenApiComponents();
        swaggerDoc.Components.Schemas = new SortedDictionary<string, IOpenApiSchema>();
        swaggerDoc.Paths = new OpenApiPaths();
        
        foreach (var service in sortedServiceInfo)
        {
            //  var service = serviceInfo[key];
            var descriptionAttribute = await _ssHelper.GetAttributeAsync<DescriptionAttribute>(
                service.Value.Service
            );

            var requestProp = service.Value.DtoType;
            Type responseProp;
            var requestProperties = service.Value.DtoType.GetProperties();
            PropertyInfo[] responseProperties;
            if (SsHelper.IsAsyncMethod(service.Value.Method))
            {
                responseProp = service.Value.Method.ReturnType
                    .GetProperties().FirstOrDefault().PropertyType;
                responseProperties = responseProp.GetProperties();
            }
            else
            {
                responseProp = service.Value.Method.ReturnType;
                responseProperties = responseProp.GetProperties();
            }

            var requestSchema = new OpenApiSchema
            {
                Type = JsonSchemaType.Object,
                Description = descriptionAttribute?.Description ?? "",
                Properties = new SortedDictionary<string, IOpenApiSchema>()
            };

            var responseSchema = new OpenApiSchema
            {
                Type = JsonSchemaType.Object,
                Properties = new SortedDictionary<string, IOpenApiSchema>()
            };

            foreach (var prop in requestProperties)
            {
                HashSet<Type> processedTypes = new HashSet<Type>();
                var s = GetOpenApiSchema(prop.PropertyType, 0, processedTypes, swaggerDoc);
                if (s != null && !requestSchema.Properties.ContainsKey(prop.Name))
                {
                    requestSchema.Properties.Add(prop.Name, s);
                }
            }

            foreach (var prop in responseProperties)
            {
                HashSet<Type> processedTypes = new HashSet<Type>();
                if (!responseSchema.Properties.ContainsKey(prop.Name))
                {
                    var s = GetOpenApiSchema(prop.PropertyType, 0, processedTypes, swaggerDoc);
                    if (s != null && !responseSchema.Properties.ContainsKey(prop.Name))
                    {
                        responseSchema.Properties.Add(prop.Name, s);
                    }
                }
            }

            // Add the schema to the Swagger document
            string endpointName = requestProp.Name;
            string theNamespace = requestProp.Namespace;
            string responseName = responseProp.Name;
            string responseNamespace = responseProp.Namespace;

            if (!swaggerDoc.Paths.ContainsKey($"{_options.RoutePath}/{endpointName}"))
            {
                swaggerDoc.Paths.Add($"{_options.RoutePath}/{endpointName}", new OpenApiPathItem()
                {
                    Operations = new Dictionary<HttpMethod, OpenApiOperation>()
                    {
                        [HttpMethod.Post] = new OpenApiOperation()
                        {
                            RequestBody = new OpenApiRequestBody()
                            {
                                Content = new SortedDictionary<string, IOpenApiMediaType>()
                                {
                                    ["application/json"] = new OpenApiMediaType()
                                    {
                                        Schema = GetSchemaReference(swaggerDoc, theNamespace, endpointName,
                                                     requestProp)
                                                 ?? new OpenApiSchema()
                                    }
                                }
                            },
                            Responses = new OpenApiResponses()
                            {
                                ["200"] = new OpenApiResponse()
                                {
                                    Description = "Success",
                                    Content = new SortedDictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType()
                                        {
                                            Schema = GetSchemaReference(swaggerDoc, responseNamespace,
                                                         responseName, responseProp)
                                                     ?? new OpenApiSchema()
                                                     {
                                                         Type = GetSchemaType(responseProp)
                                                     }
                                        }
                                    }
                                },
                                ["299"] = new OpenApiResponse()
                                {
                                    Description = "Partial Success"
                                },
                                ["400"] = new OpenApiResponse()
                                {
                                    Description = "Bad Request"
                                },
                                ["401"] = new OpenApiResponse()
                                {
                                    Description = "Unauthorized"
                                },
                                ["403"] = new OpenApiResponse()
                                {
                                    Description = "Forbidden"
                                },
                                ["429"] = new OpenApiResponse()
                                {
                                    Description = "Too Many Requests"
                                },
                                ["500"] = new OpenApiResponse()
                                {
                                    Description = "Internal Server Error"
                                },
                                ["502"] = new OpenApiResponse()
                                {
                                    Description = "Bad Gateway"
                                },
                                ["504"] = new OpenApiResponse()
                                {
                                    Description = "Gateway Timeout"
                                }
                            }
                        }
                    }
                });
            }

            AddComponents(swaggerDoc, theNamespace, endpointName, requestSchema, requestProp);
            AddComponents(swaggerDoc, responseNamespace, responseName, responseSchema, responseProp);
        }

        var sb = new StringBuilder();
        swaggerDoc.SerializeAsV3(new OpenApiJsonWriter(new StringWriter(sb)));
        return sb.ToString();
    }

    private static JsonSchemaType? GetSchemaType(Type type)
    {
        // If the type is a built-in type, return null
        if (type == typeof(string))
        {
            return JsonSchemaType.String;
        }
        else if (type == typeof(decimal) || type == typeof(double) || type == typeof(float))
        {
            return JsonSchemaType.Number;
        }
        else if (type == typeof(int))
        {
            return JsonSchemaType.Integer;
        }
        else if (type == typeof(bool))
        {
            return JsonSchemaType.Boolean;
        }
        else if (type == typeof(DateTime))
        {
            return JsonSchemaType.String;
        }
        else if (type.IsPrimitive || type == typeof(object))
        {
            return JsonSchemaType.Object;
        }

        return null;
    }

    private static void AddComponents(OpenApiDocument swaggerDoc, string? theNamespace, string endpointName,
        OpenApiSchema schema, Type type)
    {
        // If the type is a built-in type, return null
        if (type.IsPrimitive || type == typeof(string) || type == typeof(decimal) || type == typeof(DateTime) ||
            type == typeof(object))
        {
            return;
        }

        if (!swaggerDoc.Components.Schemas.ContainsKey($"{theNamespace}.{endpointName}"))
        {
            swaggerDoc.Components.Schemas.Add($"{theNamespace}.{endpointName}",
                schema);
        }
    }

    private static IOpenApiSchema? GetSchemaReference(OpenApiDocument swaggerDoc, string? objectNamespace,
        string name, Type type)
    {
        // If the type is a built-in type, return null
        if (type.IsPrimitive || type == typeof(string) || type == typeof(decimal) || type == typeof(DateTime) ||
            type == typeof(object))
        {
            return null;
        }

        return new OpenApiSchemaReference($"{objectNamespace}.{name}", swaggerDoc);
    }

    private IOpenApiSchema GetOpenApiSchema(Type type, int level, HashSet<Type> processedTypes,
        OpenApiDocument swaggerDoc)
    {
        if (level > 10)
        {
            return new OpenApiSchema { Description = "Recursion limit reached" };
        }

        if (processedTypes.Contains(type))
        {
            return null;
        }

        if (type == typeof(string))
        {
            return new OpenApiSchema { Type = JsonSchemaType.String };
        }

        if (type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte))
        {
            return new OpenApiSchema { Type = JsonSchemaType.Integer };
        }

        if (type == typeof(bool))
        {
            return new OpenApiSchema { Type = JsonSchemaType.Boolean };
        }

        if (type == typeof(DateTime))
        {
            return new OpenApiSchema { Type = JsonSchemaType.String };
        }

        if (type == typeof(decimal) || type == typeof(double) || type == typeof(float))
        {
            return new OpenApiSchema { Type = JsonSchemaType.Number };
        }

        if(type ==typeof(int[])) return new OpenApiSchema { Type = JsonSchemaType.Array, Items = new OpenApiSchema { Type = JsonSchemaType.Integer } };
        if(type ==typeof(string[])) return new OpenApiSchema { Type = JsonSchemaType.Array, Items = new OpenApiSchema { Type = JsonSchemaType.String } };
        if(type ==typeof(decimal[])) return new OpenApiSchema { Type = JsonSchemaType.Array, Items = new OpenApiSchema { Type = JsonSchemaType.Number } };
        if(type ==typeof(double[])) return new OpenApiSchema { Type = JsonSchemaType.Array, Items = new OpenApiSchema { Type = JsonSchemaType.Number } };
        if(type ==typeof(float[])) return new OpenApiSchema { Type = JsonSchemaType.Array, Items = new OpenApiSchema { Type = JsonSchemaType.Number } };
        if(type ==typeof(DateTime[])) return new OpenApiSchema { Type = JsonSchemaType.Array, Items = new OpenApiSchema { Type = JsonSchemaType.String } };
        if(type ==typeof(bool[])) return new OpenApiSchema { Type = JsonSchemaType.Array, Items = new OpenApiSchema { Type = JsonSchemaType.Boolean } };
        if(type == typeof(byte[])) return new OpenApiSchema { Type = JsonSchemaType.String, Format = "byte" };
        if (type == typeof(System.Guid)) return new OpenApiSchema { Type = JsonSchemaType.String, Format = "uuid" };
        if (type == typeof(System.DateTimeOffset)) return new OpenApiSchema { Type = JsonSchemaType.String, Format = "date-time" };
        if(type == typeof(System.Char)) return new OpenApiSchema { Type = JsonSchemaType.String, Format = "char" };
        
        return GetCustomObjectOpenApiSchema(type, level, processedTypes, swaggerDoc);
    }

    private IOpenApiSchema GetCustomObjectOpenApiSchema(Type type, int level, HashSet<Type> processedTypes,
        OpenApiDocument swaggerDoc)
    {
        if (type == typeof(System.Object)) return null;
        
        
        // If the type is a TimeZoneInfo
        if (type == typeof(TimeZoneInfo))
        {
            return new OpenApiSchema
            {
                Type = JsonSchemaType.String
            };
        }
        
        // If the type is a TimeSpan
        if (type == typeof(TimeSpan))
        {
            return new OpenApiSchema
            {
                Type = JsonSchemaType.String,
                Format = "duration"
            };
        }
        
        // If the type is a Nullable<T>
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Nullable<>))
        {
            // Get the underlying type of the nullable type
            var underlyingType = Nullable.GetUnderlyingType(type);
            // Return the OpenAPI schema of the underlying type
            return GetOpenApiSchema(underlyingType, level + 1, processedTypes, swaggerDoc);
        }
        
        // If the type is a KeyValuePair
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
        {
            var keyValuePairSchema = new OpenApiSchema
            {
                Type = JsonSchemaType.Object,
                Properties = new SortedDictionary<string, IOpenApiSchema>()
            };

            var keyType = type.GetGenericArguments()[0];
            var valueType = type.GetGenericArguments()[1];

            var keySchema = GetOpenApiSchema(keyType, level + 1, processedTypes, swaggerDoc);
            if (keySchema != null)
            {
                keyValuePairSchema.Properties.Add("Key", keySchema);
            }

            var valueSchema = GetOpenApiSchema(valueType, level + 1, processedTypes, swaggerDoc);
            if (valueSchema != null)
            {
                keyValuePairSchema.Properties.Add("Value", valueSchema);
            }

            return keyValuePairSchema;
        }
        
        // If the type is a Tuple
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Tuple<>))
        {
            var tupleSchema = new OpenApiSchema
            {
                Type = JsonSchemaType.Object,
                Properties = new SortedDictionary<string, IOpenApiSchema>()
            };

            var tupleArguments = type.GetGenericArguments();
            for (int i = 0; i < tupleArguments.Length; i++)
            {
                var s = GetOpenApiSchema(tupleArguments[i], level + 1, processedTypes, swaggerDoc);
                if (s != null)
                {
                    tupleSchema.Properties.Add($"Item{i + 1}", s);
                }
            }

            return tupleSchema;
        }
        
        // If the type is a Tuple<T1, T2>
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Tuple<,>))
        {
            var tupleSchema = new OpenApiSchema
            {
                Type = JsonSchemaType.Object,
                Properties = new SortedDictionary<string, IOpenApiSchema>()
            };

            var tupleArguments = type.GetGenericArguments();
            for (int i = 0; i < tupleArguments.Length; i++)
            {
                var s = GetOpenApiSchema(tupleArguments[i], level + 1, processedTypes, swaggerDoc);
                if (s != null)
                {
                    tupleSchema.Properties.Add($"Item{i + 1}", s);
                }
            }

            return tupleSchema;
        }
        
        // If the type is an array of DayOfWeek
        if (type.IsArray && type.GetElementType() == typeof(DayOfWeek))
        {
            return new OpenApiSchema
            {
                Type = JsonSchemaType.Array,
                Items = new OpenApiSchema
                {
                    Type = JsonSchemaType.String,
                    Enum = Enum.GetNames(typeof(DayOfWeek)).Select(name => (JsonNode)JsonValue.Create(name)).ToList()
                }
            };
        }
        
        
        // If the type is a List
        if (type.IsGenericType && (type.GetGenericTypeDefinition() == typeof(List<>) 
                                   || type.GetGenericTypeDefinition() == typeof(IEnumerable<>) 
                                   || type.GetGenericTypeDefinition() == typeof(IList<>)
                                   || type.GetGenericTypeDefinition() == typeof(ICollection<>)
                                   ))
        {
            return new OpenApiSchema
            {
                Type = JsonSchemaType.Array,
                Items = GetOpenApiSchema(type.GetGenericArguments()[0], level + 1, processedTypes, swaggerDoc)
            };
        }

        // If the type is a Dictionary or IDictionary
        if (type.IsGenericType && (type.GetGenericTypeDefinition() == typeof(Dictionary<,>) || type.GetGenericTypeDefinition() == typeof(IDictionary<,>)))
        {
            return new OpenApiSchema
            {
                Type = JsonSchemaType.Object,
                AdditionalProperties = GetOpenApiSchema(type.GetGenericArguments()[1], level + 1, processedTypes, swaggerDoc)
            };
        }
        
        // If the type is a custom object. The full definition is registered once under
        // components/schemas and every usage points at it with a $ref.
        var schemaId = $"{type.Namespace}.{type.Name}";
        var schema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new SortedDictionary<string, IOpenApiSchema>()
        };

        processedTypes.Add(type);
        foreach (var prop in type.GetProperties())
        {
            if (!schema.Properties.ContainsKey(prop.Name))
            {
                var s = GetOpenApiSchema(prop.PropertyType, level + 1, processedTypes, swaggerDoc);
                if (s != null)
                {
                    schema.Properties.Add(prop.Name, s);
                }
            }
        }

        if (!swaggerDoc.Components.Schemas.ContainsKey(schemaId))
        {
            swaggerDoc.Components.Schemas.Add(schemaId, schema);
        }

        return new OpenApiSchemaReference(schemaId, swaggerDoc);
    }
}