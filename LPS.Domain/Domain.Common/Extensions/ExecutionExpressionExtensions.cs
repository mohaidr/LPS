using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LPS.Domain.Domain.Common.Interfaces;

namespace LPS.Domain.Domain.Common.Extensions
{
    public static class ExecutionExpressionExtensions
    {
        public static async Task RunExpressionsAsync(this IExpressionEvaluator evaluator,
            IEnumerable<string> expressions, string sessionId, CancellationToken token)
        {
            if (expressions == null)
                return;

            foreach (var expression in expressions)
                await evaluator.RunAsync(expression, sessionId, token);
        }
    }
}
