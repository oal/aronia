using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace Aronia.EntityFrameworkCore;

/// <summary>Translates <see cref="AroniaFunctions"/> to a storage's field expressions.</summary>
internal abstract class FieldTranslator : IMethodCallTranslator
{
    public SqlExpression? Translate(SqlExpression? instance, MethodInfo method, IReadOnlyList<SqlExpression> arguments, IDiagnosticsLogger<DbLoggerCategory.Query> logger)
    {
        if (method.DeclaringType != typeof(AroniaFunctions) || arguments is not [var document, SqlConstantExpression { Value: string key }])
        {
            return null;
        }
        return method.Name switch
        {
            nameof(AroniaFunctions.SortKey) => SortKey(document, key),
            nameof(AroniaFunctions.Reference) => Reference(document, key, method.ReturnType),
            _ => Scalar(document, key, method.ReturnType),
        };
    }

    protected abstract SqlExpression SortKey(SqlExpression sortKeys, string key);

    protected abstract SqlExpression Reference(SqlExpression document, string key, Type type);

    protected abstract SqlExpression Scalar(SqlExpression document, string key, Type type);
}
