using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Text.Json;

namespace LPS.Infrastructure.Common
{
    public static class DeepCloneExtension
    {

        public static Dictionary<TKey, TValue> DeepClone<TKey, TValue>(this Dictionary<TKey, TValue> toClone)
        {
            return toClone.ToDictionary(
                entry => entry.Key,
                entry => CloneObject(entry.Value)
            );
        }

        public static TValue CloneObject<TValue>(this TValue obj)
        {
            if (obj == null)
            {
                return obj; // Null objects are directly returned
            }

            if (obj is ICloneable cloneable)
            {
                // If the object implements ICloneable, use its Clone method
                return (TValue)cloneable.Clone();
            }
            else if (obj is ValueType || obj.GetType().IsPrimitive || obj.GetType().IsEnum)
            {
                // If it's a value type or primitive type, just return the object
                return obj;
            }
            else if (obj is IEnumerable<object> enumerable)
            {
                // If it's an IEnumerable, clone each item in the collection
                Type itemType = obj.GetType().GetGenericArguments().First();
                var clonedList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(itemType));

                foreach (var item in enumerable)
                {
                    clonedList.Add(CloneObject(item));
                }

                return (TValue)clonedList;
            }
            else
            {
                return DeepCloneByJson(obj);
            }
        }

        private static TValue DeepCloneByJson<TValue>(TValue obj)
        {
            if (obj == null)
                throw new ArgumentNullException(nameof(obj));

            var runtimeType = obj.GetType();
            string jsonString = JsonSerializer.Serialize(obj, runtimeType, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                WriteIndented = false, // Writing indentation isn't necessary for cloning
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault
            });

            return (TValue)JsonSerializer.Deserialize(jsonString, runtimeType, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
        }

    }
}
