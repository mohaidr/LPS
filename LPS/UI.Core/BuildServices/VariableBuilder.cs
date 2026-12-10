using LPS.Domain.Common.Interfaces;
using LPS.Domain.Domain.Common.Enums;
using LPS.Domain.Domain.Common.Extensions;
using LPS.Domain.Domain.Common.Interfaces;
using LPS.UI.Common.DTOs;

namespace LPS.UI.Core.BuildServices;

internal static class VariableBuilder
{
    internal static async Task<IVariableHolder> CreateAsync(
        IVariableFactory factory, VariableDto variable, CancellationToken token)
    {
        var type = variable.As.ToVariableType();
        return type switch
        {
            VariableType.String or VariableType.QString or VariableType.JsonString or VariableType.XmlString
                or VariableType.CsvString or VariableType.QJsonString or VariableType.QXmlString or VariableType.QCsvString
                => await factory.CreateStringAsync(variable.Value, type, variable.Regex, true, token),
            VariableType.Int or VariableType.Double or VariableType.Float or VariableType.Decimal
                => await factory.CreateNumberAsync(variable.Value, type, true, token),
            VariableType.Boolean => await factory.CreateBooleanAsync(variable.Value, true, token),
            _ => throw new NotSupportedException($"Variable type '{type}' is not supported.")
        };
    }
}
