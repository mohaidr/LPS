using System;
using System.Collections;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Reflection;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;
using System.Collections.Generic;
using System.ComponentModel;
using YamlDotNet.Serialization.TypeInspectors;
using YamlDotNet.Core;
using LPS.Infrastructure.Common.LPSSerializer;
namespace LPS.Infrastructure.Common
{
    public static class SerializationHelper
    {
        private static readonly JsonSerializerOptions JsonSerializerOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
            Converters = { new JsonAliasConverter<object>() },
        };
        private static readonly DefaultValuesHandling YamlCurrentDefaultValuesHandling = DefaultValuesHandling.OmitDefaults;

        public static bool OmitsYamlDefaults => (YamlCurrentDefaultValuesHandling & DefaultValuesHandling.OmitDefaults) != 0;
        public static bool OmitsEmptyYamlValues => YamlCurrentDefaultValuesHandling == DefaultValuesHandling.OmitDefaults;

        public static object GetYamlPropertyDefault(PropertyInfo property)
        {
            var declared = property.GetCustomAttribute<DefaultValueAttribute>();
            return declared != null ? declared.Value
                : property.PropertyType.IsValueType ? Activator.CreateInstance(property.PropertyType) : null;
        }

        public static IReadOnlyList<object> GetOmittedYamlPropertyValues(PropertyInfo property, object instance)
        {
            var values = new List<object>();
            var declaredDefault = GetYamlPropertyDefault(property);
            var clrDefault = property.PropertyType.IsValueType ? Activator.CreateInstance(property.PropertyType) : null;
            var candidates = new List<object> { clrDefault, declaredDefault };
            if (property.PropertyType == typeof(string)) candidates.Add(string.Empty);
            var nullableType = Nullable.GetUnderlyingType(property.PropertyType);
            if (nullableType != null) candidates.Add(Activator.CreateInstance(nullableType));
            var member = property.GetCustomAttribute<YamlMemberAttribute>();
            var name = member?.Alias ?? property.Name;
            if (member?.ApplyNamingConventions != false) name = CamelCaseNamingConvention.Instance.Apply(name);
            var serialize = typeof(SerializationHelper).GetMethod(nameof(SerializeToYaml))
                .MakeGenericMethod(instance.GetType());
            var original = property.GetValue(instance);
            // Probe the real export pipeline, including cloning, cleanup, aliases and per-property YAML rules.
            try
            {
                foreach (var candidate in candidates.Distinct())
                {
                    if (!property.CanWrite && !Equals(candidate, original)) continue;
                    if (property.CanWrite) property.SetValue(instance, candidate);
                    var yaml = (string)serialize.Invoke(null, new[] { instance });
                    var exported = YamlDeserializer.Deserialize<Dictionary<string, object>>(yaml)
                        ?? throw new InvalidOperationException("YAML export did not produce a property mapping.");
                    if (!exported.ContainsKey(name)) values.Add(candidate);
                }
            }
            finally { if (property.CanWrite) property.SetValue(instance, original); }
            return values;
        }

        private static readonly ISerializer YamlSerializer = new SerializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .ConfigureDefaultValuesHandling(YamlCurrentDefaultValuesHandling)
            .Build();

        private static readonly IDeserializer YamlDeserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .WithTypeConverter(new YamlAliasConverter())
            .Build();

        public static bool IsSerializable<T>(Type type = null)
        {
            type = type ?? typeof(T);
            if (IsSerializableAttribute(type))
            {
                return true;
            }

            try
            {
                object obj = Activator.CreateInstance(type);
                JsonSerializer.Serialize(obj);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsSerializableAttribute(Type type)
        {
            return type.GetCustomAttributes(typeof(SerializableAttribute), true).Any();
        }

        public static string Serialize<T>(T obj)
        {
            try
            {
                var serializableObject = obj.CloneObject();
                if (JsonSerializerOptions.DefaultIgnoreCondition == JsonIgnoreCondition.WhenWritingDefault)
                {
                    CleanDefaultValues(serializableObject);
                }
                return JsonSerializer.Serialize(serializableObject,
                    serializableObject?.GetType() ?? typeof(T), JsonSerializerOptions);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Serialization Has Failed: {ex.Message}");
            }
        }

        public static string SerializeToYaml<T>(T obj)
        {
            try
            {
                var serializableObject = obj.CloneObject();
                if (YamlCurrentDefaultValuesHandling == DefaultValuesHandling.OmitDefaults)
                {
                    CleanDefaultValues(serializableObject);
                }
                return YamlSerializer.Serialize(serializableObject);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"YAML Serialization Has Failed: {ex.Message}");
            }
        }

        public static T Deserialize<T>(string jsonString)
        {
            try
            {
                return JsonSerializer.Deserialize<T>(jsonString, JsonSerializerOptions);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Deserialization Has Failed: {ex.Message}");
            }
        }

        public static T DeserializeFromYaml<T>(string yamlString)
        {
            try
            {
                return YamlDeserializer.Deserialize<T>(yamlString);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"YAML Deserialization Has Failed: {ex.Message} {ex.InnerException?.Message}");
            }
        }
        private static T CleanDefaultValues<T>(T obj)
        {
            if (obj == null) return default;

            foreach (var prop in obj.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                // Skip properties that have index parameters or no setters
                if (prop.GetIndexParameters().Length > 0 || !prop.CanWrite)
                {
                    continue;
                }

                var value = prop.GetValue(obj);

                // Recursively clean nested objects
                if (value != null && !IsDefaultValue(value))
                {
                    if (value is IEnumerable enumerable && !(value is string))
                    {
                        foreach (var item in enumerable)
                        {
                            CleanDefaultValues(item);
                        }
                    }
                    else
                    {
                        CleanDefaultValues(value);
                    }
                }

                // Set property to null if it has a default value
                if (IsDefaultValue(value))
                {
                    prop.SetValue(obj, null);
                }
            }

            return obj;
        }


        public static bool IsDefaultValue(object value)
        {
            if (value == null) return true;

            Type type = value.GetType();

            if (type.IsValueType && Activator.CreateInstance(type)?.Equals(value) == true)
                return true;

            if (value is IEnumerable && !((IEnumerable)value).Cast<object>().Any())
                return true;

            if (type == typeof(string) && string.IsNullOrEmpty((string)value))
                return true;

            return false;
        }
    }
}
