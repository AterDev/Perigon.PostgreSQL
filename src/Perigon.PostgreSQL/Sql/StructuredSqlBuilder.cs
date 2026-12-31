using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using Perigon.PostgreSQL.Expressions;
using Perigon.PostgreSQL.Metadata;
using Perigon.PostgreSQL.Query;

namespace Perigon.PostgreSQL.Sql;

internal static class StructuredSqlBuilder
{
    public static BoundSql Build(IQueryable source)
    {
        return Build(source.Expression);
    }

    public static BoundSql Build(Expression expression)
    {
        if (TryBuildPostGroupByQuery(expression, out var groupedQuery))
        {
            return groupedQuery;
        }

        if (TryBuildPostProjectionQuery(expression, out var projectedQuery))
        {
            return projectedQuery;
        }

        if (expression is AutoProjectionExpression autoProjection)
        {
            return BuildAutoProjection(autoProjection);
        }

        if (expression is MethodCallExpression call && call.Method.DeclaringType == typeof(Queryable))
        {
            if (call.Method.Name == nameof(Queryable.Distinct))
            {
                if (HasOrdering(call.Arguments[0]))
                {
                    throw new UnsupportedQueryExpressionException(
                        "Distinct over an ordered query is not supported; apply Distinct before OrderBy.");
                }

                return WithDistinct(Build(call.Arguments[0]));
            }

            if (call.Method.Name == nameof(Queryable.Select))
            {
                var selector = UnquoteLambda(call.Arguments[1]);
                if (call.Arguments[0] is MethodCallExpression groupBy &&
                    groupBy.Method.Name == nameof(Queryable.GroupBy))
                {
                    return BuildGroupBy(groupBy, selector);
                }

                return BuildProjection(call.Arguments[0], selector);
            }

            if (call.Method.Name == nameof(Queryable.Join))
            {
                return BuildJoin(call);
            }

            if (call.Method.Name == nameof(Queryable.SelectMany) &&
                call.Arguments[0] is MethodCallExpression groupJoin &&
                groupJoin.Method.Name == nameof(Queryable.GroupJoin))
            {
                return BuildLeftJoin(groupJoin, UnquoteLambda(call.Arguments[2]));
            }
        }

        var model = ResolveEntityModel(expression);
        if (SimpleQueryTemplateCache.TryBuild(model, expression, out var cachedSql))
        {
            return cachedSql;
        }

        return SelectSqlBuilder.Build(model, QueryModelFactory.Create(expression));
    }

    private static bool TryBuildPostProjectionQuery(
        Expression expression,
        [NotNullWhen(true)] out BoundSql? sql)
    {
        var query = new PostProjectionQuery();
        if (!TryReadPostProjectionQuery(expression, query, out var projectionRoot) ||
            !query.HasPostOperation ||
            (query.HasDistinct && query.IsOnlyDistinct))
        {
            sql = null;
            return false;
        }

        if (projectionRoot.SourceExpression is MethodCallExpression groupBy &&
            groupBy.Method.DeclaringType == typeof(Queryable) &&
            groupBy.Method.Name == nameof(Queryable.GroupBy))
        {
            if (query.HasDistinct)
            {
                throw new UnsupportedQueryExpressionException(
                    "Distinct after a GroupBy projection is not supported in post-projection translation.");
            }

            sql = null;
            return false;
        }

        var selector = projectionRoot.Selector;
        var inner = projectionRoot.AutoProjection is { } auto
            ? BuildAutoProjection(auto)
            : BuildProjection(
                projectionRoot.SourceExpression,
                selector ?? throw new InvalidOperationException("A Select projection root must include its selector."));
        if (inner.NonNullableAggregateColumns.Count > 0)
        {
            throw new UnsupportedQueryExpressionException(
                "Post-projection operators are not supported for non-nullable aggregate projections.");
        }
        if (query.HasDistinct)
        {
            if (HasOrdering(projectionRoot.SourceExpression))
            {
                throw new UnsupportedQueryExpressionException(
                    "Distinct over an ordered query is not supported; apply Distinct before OrderBy.");
            }

            inner = WithDistinct(inner);
        }
        var parameters = new ParameterBag(inner.Parameters);
        var translator = new ProjectedSqlExpressionTranslator(
            parameters,
            "p",
            scalarProjectionName: selector is null ? null : ReadScalarProjectionName(selector.Body));
        var commandText = $"SELECT * FROM ({inner.CommandText}) AS p";

        if (query.Predicates.Count > 0)
        {
            commandText += " WHERE " + string.Join(" AND ", query.Predicates.Select(translator.TranslatePredicate));
        }

        if (query.Orderings.Count > 0)
        {
            var orderings = query.Orderings.Select(o =>
                translator.TranslateMember(o.KeySelector) + (o.Descending ? " DESC" : " ASC"));
            commandText += " ORDER BY " + string.Join(", ", orderings);
        }

        if (query.Take is not null)
        {
            commandText += " LIMIT " + parameters.Add(query.Take.Value);
        }

        if (query.Skip is not null)
        {
            commandText += " OFFSET " + parameters.Add(query.Skip.Value);
        }

        sql = new BoundSql(commandText, parameters.Parameters);
        return true;
    }

    private static string? ReadScalarProjectionName(Expression expression)
    {
        expression = StripConvert(expression);
        return expression is MemberExpression member && member.Expression is not null
            ? member.Member.Name
            : null;
    }

    private static BoundSql WithDistinct(BoundSql sql)
    {
        const string select = "SELECT ";
        const string selectDistinct = "SELECT DISTINCT ";
        return sql.CommandText.StartsWith(selectDistinct, StringComparison.Ordinal)
            ? sql
            : sql.CommandText.StartsWith(select, StringComparison.Ordinal)
                ? new BoundSql(selectDistinct + sql.CommandText[select.Length..], sql.Parameters, sql.NonNullableAggregateColumns)
                : throw new UnsupportedQueryExpressionException("Distinct can only be applied to SELECT queries.");
    }

    private static bool TryBuildPostGroupByQuery(Expression expression, [NotNullWhen(true)] out BoundSql? sql)
    {
        var query = new PostProjectionQuery();
        if (!TryReadPostProjectionQuery(expression, query, out var projectionRoot) || !query.HasPostOperation)
        {
            sql = null;
            return false;
        }

        if (projectionRoot.Selector is not { } selector ||
            projectionRoot.SourceExpression is not MethodCallExpression groupBy ||
            groupBy.Method.DeclaringType != typeof(Queryable) ||
            groupBy.Method.Name != nameof(Queryable.GroupBy))
        {
            sql = null;
            return false;
        }

        if (TryBuildGroupByHavingQuery(groupBy, selector, query, out sql))
        {
            return true;
        }

        var inner = BuildGroupBy(groupBy, selector);
        var parameters = new ParameterBag(inner.Parameters);
        var translator = new ProjectedSqlExpressionTranslator(parameters, "g",
            scalarProjectionName: IsScalarGroupProjection(selector.Body) ? "value" : null);
        var commandText = $"SELECT * FROM ({inner.CommandText}) AS g";

        if (query.Predicates.Count > 0)
        {
            commandText += " WHERE " + string.Join(" AND ", query.Predicates.Select(translator.TranslatePredicate));
        }

        if (query.Orderings.Count > 0)
        {
            var orderings = query.Orderings.Select(o =>
                translator.TranslateMember(o.KeySelector) + (o.Descending ? " DESC" : " ASC"));
            commandText += " ORDER BY " + string.Join(", ", orderings);
        }

        if (query.Take is not null)
        {
            commandText += " LIMIT " + parameters.Add(query.Take.Value);
        }

        if (query.Skip is not null)
        {
            commandText += " OFFSET " + parameters.Add(query.Skip.Value);
        }

        sql = new BoundSql(commandText, parameters.Parameters);
        return true;
    }

    private static bool TryBuildGroupByHavingQuery(
        MethodCallExpression groupBy,
        LambdaExpression selector,
        PostProjectionQuery query,
        [NotNullWhen(true)] out BoundSql? sql)
    {
        if (query.Predicates.Count == 0 || query.Orderings.Count > 0 || query.Take is not null || query.Skip is not null ||
            IsScalarGroupProjection(selector.Body))
        {
            sql = null;
            return false;
        }

        var groupQuery = BuildGroupByQuery(groupBy, selector);
        var translator = new ProjectedSqlExpressionTranslator(groupQuery.Parameters, projectionSql: groupQuery.ProjectionSql);
        var commandText = groupQuery.CommandText + " HAVING " + string.Join(" AND ", query.Predicates.Select(translator.TranslatePredicate));
        sql = new BoundSql(commandText, groupQuery.Parameters.Parameters);
        return true;
    }

    private static bool TryReadPostProjectionQuery(
        Expression expression,
        PostProjectionQuery query,
        [NotNullWhen(true)] out ProjectionRoot? projectionRoot)
    {
        if (expression is AutoProjectionExpression autoProjection)
        {
            projectionRoot = new ProjectionRoot(
                autoProjection.SourceExpression,
                Selector: null,
                AutoProjection: autoProjection);
            return true;
        }

        if (expression is MethodCallExpression call && call.Method.DeclaringType == typeof(Queryable))
        {
            if (call.Method.Name == nameof(Queryable.Select))
            {
                projectionRoot = new ProjectionRoot(
                    call.Arguments[0],
                    UnquoteLambda(call.Arguments[1]),
                    AutoProjection: null);
                return true;
            }

            if (IsPostProjectionOperator(call.Method.Name) &&
                TryReadPostProjectionQuery(call.Arguments[0], query, out projectionRoot))
            {
                switch (call.Method.Name)
                {
                    case nameof(Queryable.Where):
                        query.AddPredicate(UnquoteLambda(call.Arguments[1]));
                        break;
                    case nameof(Queryable.Distinct):
                        query.AddDistinct();
                        break;
                    case nameof(Queryable.OrderBy):
                        query.AddOrdering(UnquoteLambda(call.Arguments[1]), false, primary: true);
                        break;
                    case nameof(Queryable.OrderByDescending):
                        query.AddOrdering(UnquoteLambda(call.Arguments[1]), true, primary: true);
                        break;
                    case nameof(Queryable.ThenBy):
                        query.AddOrdering(UnquoteLambda(call.Arguments[1]), false, primary: false);
                        break;
                    case nameof(Queryable.ThenByDescending):
                        query.AddOrdering(UnquoteLambda(call.Arguments[1]), true, primary: false);
                        break;
                    case nameof(Queryable.Skip):
                        query.AddSkip(ReadInt(call.Arguments[1]));
                        break;
                    case nameof(Queryable.Take):
                        query.AddTake(ReadInt(call.Arguments[1]));
                        break;
                }

                return true;
            }
        }

        projectionRoot = null;
        return false;
    }

    private static bool IsPostProjectionOperator(string methodName)
    {
        return methodName is nameof(Queryable.Where)
            or nameof(Queryable.OrderBy)
            or nameof(Queryable.OrderByDescending)
            or nameof(Queryable.ThenBy)
            or nameof(Queryable.ThenByDescending)
            or nameof(Queryable.Skip)
            or nameof(Queryable.Take)
            or nameof(Queryable.Distinct);
    }

    private static bool HasOrdering(Expression expression)
    {
        expression = StripConvert(expression);
        if (expression is AutoProjectionExpression autoProjection)
        {
            return HasOrdering(autoProjection.SourceExpression);
        }

        if (expression is not MethodCallExpression call ||
            call.Method.DeclaringType != typeof(Queryable))
        {
            return false;
        }

        if (call.Method.Name is nameof(Queryable.OrderBy)
            or nameof(Queryable.OrderByDescending)
            or nameof(Queryable.ThenBy)
            or nameof(Queryable.ThenByDescending))
        {
            return true;
        }

        return call.Arguments.Count > 0 && HasOrdering(call.Arguments[0]);
    }

    private static BoundSql BuildProjection(Expression sourceExpression, LambdaExpression selector)
    {
        var model = ResolveEntityModel(sourceExpression);
        var parameters = new ParameterBag();
        const string alias = "e";
        var aliases = new Dictionary<ParameterExpression, (EntityModel Model, string Alias)>
        {
            [selector.Parameters[0]] = (model, alias)
        };
        var selections = ReadSelections(selector.Body, aliases, parameters: parameters);

        var sql = $"SELECT {string.Join(", ", selections)} FROM {model.StoreObjectName} AS {alias}";
        var queryModel = QueryModelFactory.Create(sourceExpression);
        AppendWhereAndOrder(model, queryModel, parameters, alias, ref sql);
        AppendLimitOffset(queryModel, parameters, ref sql);
        var nonNullableAggregateColumns = ReadNonNullableAggregateOutputs(selector.Body);
        return new BoundSql(sql, parameters.Parameters, nonNullableAggregateColumns);
    }

    private static BoundSql BuildAutoProjection(AutoProjectionExpression projection)
    {
        var model = ResolveEntityModel(projection.SourceExpression);
        var parameters = new ParameterBag();
        const string alias = "e";
        var selections = projection.Properties.Select(property =>
        {
            var column = model.GetColumn(property.SourcePropertyName);
            return $"{alias}.{Identifier.Quote(column.ColumnName)} AS {Identifier.Quote(property.TargetPropertyName)}";
        });

        var sql = $"SELECT {string.Join(", ", selections)} FROM {model.StoreObjectName} AS {alias}";
        var queryModel = QueryModelFactory.Create(projection.SourceExpression);
        AppendWhereAndOrder(model, queryModel, parameters, alias, ref sql);
        AppendLimitOffset(queryModel, parameters, ref sql);
        return new BoundSql(sql, parameters.Parameters);
    }

    private static BoundSql BuildJoin(MethodCallExpression join)
    {
        var outerExpression = join.Arguments[0];
        var innerExpression = join.Arguments[1];
        var outerModel = ResolveEntityModel(outerExpression);
        var innerModel = ResolveEntityModel(innerExpression);
        var outerKey = UnquoteLambda(join.Arguments[2]);
        var innerKey = UnquoteLambda(join.Arguments[3]);
        var resultSelector = UnquoteLambda(join.Arguments[4]);
        var parameters = new ParameterBag();

        const string outerAlias = "o";
        const string innerAlias = "i";
        var aliases = new Dictionary<ParameterExpression, (EntityModel Model, string Alias)>
        {
            [outerKey.Parameters[0]] = (outerModel, outerAlias),
            [innerKey.Parameters[0]] = (innerModel, innerAlias),
            [resultSelector.Parameters[0]] = (outerModel, outerAlias),
            [resultSelector.Parameters[1]] = (innerModel, innerAlias)
        };

        var selections = ReadSelections(resultSelector.Body, aliases);
        var onLeft = TranslateMember(outerKey.Body, aliases);
        var onRight = TranslateMember(innerKey.Body, aliases);
        var outerQuery = QueryModelFactory.Create(outerExpression);
        var innerQuery = QueryModelFactory.Create(innerExpression);
        EnsureJoinSourceShape(innerQuery, "inner");
        var pagedOuter = outerQuery.Skip is not null || outerQuery.Take is not null;
        var outerSource = pagedOuter
            ? BuildPagedJoinOuter(outerExpression, outerModel, outerQuery, parameters, outerAlias)
            : $"{outerModel.StoreObjectName} AS {outerAlias}";
        var sql = $"SELECT {string.Join(", ", selections)} FROM {outerSource} INNER JOIN {innerModel.StoreObjectName} AS {innerAlias} ON {onLeft} = {onRight}";
        var predicates = new List<string>();
        if (innerQuery.Predicates.Count > 0)
        {
            var translator = new SqlExpressionTranslator(innerModel, parameters, innerAlias);
            predicates.AddRange(innerQuery.Predicates.Select(translator.TranslatePredicate));
        }

        if (!pagedOuter && outerQuery.Predicates.Count > 0)
        {
            var translator = new SqlExpressionTranslator(outerModel, parameters, outerAlias);
            predicates.AddRange(outerQuery.Predicates.Select(translator.TranslatePredicate));
        }

        if (predicates.Count > 0)
        {
            sql += " WHERE " + string.Join(" AND ", predicates);
        }

        if (pagedOuter)
            AppendJoinOuterOrder(outerModel, outerQuery, parameters, outerAlias, ref sql);
        else
            AppendOrderAndLimit(outerModel, outerQuery, parameters, outerAlias, ref sql);

        return new BoundSql(sql, parameters.Parameters);
    }

    private static BoundSql BuildLeftJoin(MethodCallExpression groupJoin, LambdaExpression resultSelector)
    {
        var outerExpression = groupJoin.Arguments[0];
        var innerExpression = groupJoin.Arguments[1];
        var outerModel = ResolveEntityModel(outerExpression);
        var innerModel = ResolveEntityModel(innerExpression);
        var outerKey = UnquoteLambda(groupJoin.Arguments[2]);
        var innerKey = UnquoteLambda(groupJoin.Arguments[3]);
        var groupResultSelector = UnquoteLambda(groupJoin.Arguments[4]);
        var parameters = new ParameterBag();

        const string outerAlias = "o";
        const string innerAlias = "i";
        var aliases = new Dictionary<ParameterExpression, (EntityModel Model, string Alias)>
        {
            [outerKey.Parameters[0]] = (outerModel, outerAlias),
            [innerKey.Parameters[0]] = (innerModel, innerAlias),
            [resultSelector.Parameters[1]] = (innerModel, innerAlias)
        };
        var transparentAliases = ReadTransparentAliases(groupResultSelector, resultSelector.Parameters[0], outerModel, outerAlias);

        var selections = ReadSelections(resultSelector.Body, aliases, transparentAliases);
        var onLeft = TranslateMember(outerKey.Body, aliases);
        var onRight = TranslateMember(innerKey.Body, aliases);
        var innerQuery = QueryModelFactory.Create(innerExpression);
        var outerQuery = QueryModelFactory.Create(outerExpression);
        EnsureJoinSourceShape(innerQuery, "inner");
        var pagedOuter = outerQuery.Skip is not null || outerQuery.Take is not null;
        var outerSource = pagedOuter
            ? BuildPagedJoinOuter(outerExpression, outerModel, outerQuery, parameters, outerAlias)
            : $"{outerModel.StoreObjectName} AS {outerAlias}";
        var joinConditions = new List<string> { $"{onLeft} = {onRight}" };
        if (innerQuery.Predicates.Count > 0)
        {
            var translator = new SqlExpressionTranslator(innerModel, parameters, innerAlias);
            joinConditions.AddRange(innerQuery.Predicates.Select(translator.TranslatePredicate));
        }

        var sql = $"SELECT {string.Join(", ", selections)} FROM {outerSource} LEFT JOIN {innerModel.StoreObjectName} AS {innerAlias} ON {string.Join(" AND ", joinConditions)}";

        if (pagedOuter)
            AppendJoinOuterOrder(outerModel, outerQuery, parameters, outerAlias, ref sql);
        else
            AppendOuterJoinQuery(outerModel, outerQuery, parameters, outerAlias, ref sql);

        return new BoundSql(sql, parameters.Parameters);
    }

    private static void AppendOuterJoinQuery(
        EntityModel model,
        QueryModel queryModel,
        ParameterBag parameters,
        string alias,
        ref string sql)
    {
        AppendWhereAndOrder(model, queryModel, parameters, alias, ref sql);
        AppendLimitOffset(queryModel, parameters, ref sql);
    }

    private static void AppendOrderAndLimit(
        EntityModel model,
        QueryModel queryModel,
        ParameterBag parameters,
        string alias,
        ref string sql)
    {
        if (queryModel.Orderings.Count > 0)
        {
            var translator = new SqlExpressionTranslator(model, parameters, alias);
            var orderings = queryModel.Orderings.Select(o =>
                translator.TranslateMember(o.KeySelector) + (o.Descending ? " DESC" : " ASC"));
            sql += " ORDER BY " + string.Join(", ", orderings);
        }

        AppendLimitOffset(queryModel, parameters, ref sql);
    }

    private static void EnsureJoinSourceShape(QueryModel query, string sourceName)
    {
        if (query.Orderings.Count > 0 || query.Skip is not null || query.Take is not null)
        {
            throw new UnsupportedQueryExpressionException(
                $"Join {sourceName} sources do not support OrderBy, ThenBy, Skip, or Take. Apply ordering or paging after the join.");
        }
    }

    private static string BuildPagedJoinOuter(Expression expression, EntityModel model, QueryModel query, ParameterBag parameters, string alias)
    {
        var sawSkip = false;
        var sawTake = false;
        var sawLaterOperation = false;
        while (expression is MethodCallExpression call && call.Method.DeclaringType == typeof(Queryable))
        {
            switch (call.Method.Name)
            {
                case nameof(Queryable.Skip):
                    if (sawSkip || sawLaterOperation) throw new UnsupportedQueryExpressionException("Unsupported operator order in paged join outer source.");
                    sawSkip = true;
                    break;
                case nameof(Queryable.Take):
                    if (sawTake || sawSkip || sawLaterOperation) throw new UnsupportedQueryExpressionException("Unsupported operator order in paged join outer source.");
                    sawTake = true;
                    break;
                default:
                    sawLaterOperation = true;
                    break;
            }
            expression = call.Arguments[0];
        }

        const string innerAlias = "p";
        var sql = $"SELECT {innerAlias}.* FROM {model.StoreObjectName} AS {innerAlias}";
        AppendWhereAndOrder(model, query, parameters, innerAlias, ref sql);
        AppendLimitOffset(query, parameters, ref sql);
        return $"({sql}) AS {alias}";
    }

    private static void AppendJoinOuterOrder(EntityModel model, QueryModel query, ParameterBag parameters, string alias, ref string sql)
    {
        if (query.Orderings.Count == 0) return;
        var translator = new SqlExpressionTranslator(model, parameters, alias);
        sql += " ORDER BY " + string.Join(", ", query.Orderings.Select(o =>
            translator.TranslateMember(o.KeySelector) + (o.Descending ? " DESC" : " ASC")));
    }

    private static BoundSql BuildGroupBy(MethodCallExpression groupBy, LambdaExpression selector)
    {
        var result = BuildGroupByQuery(groupBy, selector);
        return new BoundSql(result.CommandText, result.Parameters.Parameters);
    }

    private static GroupByBuildResult BuildGroupByQuery(MethodCallExpression groupBy, LambdaExpression selector)
    {
        var sourceExpression = groupBy.Arguments[0];
        var model = ResolveEntityModel(sourceExpression);
        var keySelector = UnquoteLambda(groupBy.Arguments[1]);
        var queryModel = QueryModelFactory.Create(sourceExpression);

        // Paging limits input rows, not the number of groups. Retain the ordering
        // inside the page and use a distinct scope for keys and aggregates.
        var pagedSource = queryModel.Skip is not null || queryModel.Take is not null
            ? SelectSqlBuilder.Build(model, queryModel)
            : null;
        var alias = pagedSource is null ? "e" : "s";
        var sourceSql = pagedSource is null ? model.StoreObjectName : $"({pagedSource.CommandText})";
        var parameters = pagedSource is null ? new ParameterBag() : new ParameterBag(pagedSource.Parameters);
        var keySql = ReadGroupKeySql(keySelector.Body, keySelector.Parameters[0], model, alias, parameters);
        var selections = ReadGroupSelections(selector.Body, selector.Parameters[0], keySql, model, alias);
        var sql = $"SELECT {string.Join(", ", selections.Select(s => $"{s.Sql} AS {Identifier.Quote(s.OutputName)}"))} FROM {sourceSql} AS {alias}";
        if (pagedSource is null)
        {
            AppendWhereAndOrder(model, queryModel, parameters, alias, ref sql, appendOrder: false);
        }
        sql += $" GROUP BY {string.Join(", ", keySql.Columns)}";
        return new GroupByBuildResult(
            sql,
            parameters,
            selections.ToDictionary(s => s.OutputName, s => s.Sql, StringComparer.Ordinal));
    }

    private static void AppendWhereAndOrder(
        EntityModel model,
        QueryModel queryModel,
        ParameterBag parameters,
        string alias,
        ref string sql,
        bool appendOrder = true)
    {
        var translator = new SqlExpressionTranslator(model, parameters, alias);
        if (queryModel.Predicates.Count > 0)
        {
            sql += " WHERE " + string.Join(" AND ", queryModel.Predicates.Select(translator.TranslatePredicate));
        }

        if (appendOrder && queryModel.Orderings.Count > 0)
        {
            var orderings = queryModel.Orderings.Select(o =>
                translator.TranslateMember(o.KeySelector) + (o.Descending ? " DESC" : " ASC"));
            sql += " ORDER BY " + string.Join(", ", orderings);
        }
    }

    private static void AppendLimitOffset(QueryModel queryModel, ParameterBag parameters, ref string sql)
    {
        if (queryModel.Take is not null)
        {
            sql += " LIMIT " + parameters.Add(queryModel.Take.Value);
        }

        if (queryModel.Skip is not null)
        {
            sql += " OFFSET " + parameters.Add(queryModel.Skip.Value);
        }
    }

    private static IReadOnlyList<string> ReadSelections(
        Expression body,
        IReadOnlyDictionary<ParameterExpression, (EntityModel Model, string Alias)> aliases,
        ParameterBag? parameters = null)
    {
        return ReadSelections(
            body,
            aliases,
            new Dictionary<(ParameterExpression Parameter, string MemberName), (EntityModel Model, string Alias)>(),
            parameters);
    }

    private static IReadOnlyList<string> ReadNonNullableAggregateOutputs(Expression body)
    {
        IEnumerable<(string Name, Expression Value)> entries = body switch
        {
            NewExpression @new => @new.Arguments.Select((value, index) =>
                (@new.Members?[index].Name ?? "value", value)),
            MemberInitExpression init => init.Bindings.OfType<MemberAssignment>()
                .Select(binding => (binding.Member.Name, binding.Expression)),
            _ => Array.Empty<(string, Expression)>()
        };

        return entries
            .Where(entry => StripConvert(entry.Value) is MethodCallExpression call &&
                call.Method.DeclaringType == typeof(Queryable) &&
                call.Method.Name is nameof(Queryable.Min) or nameof(Queryable.Max) or nameof(Queryable.Average) &&
                Nullable.GetUnderlyingType(call.Type) is null)
            .Select(entry => entry.Name)
            .ToArray();
    }

    private static IReadOnlyList<string> ReadSelections(
        Expression body,
        IReadOnlyDictionary<ParameterExpression, (EntityModel Model, string Alias)> aliases,
        IReadOnlyDictionary<(ParameterExpression Parameter, string MemberName), (EntityModel Model, string Alias)> transparentAliases,
        ParameterBag? parameters = null)
    {
        return body switch
        {
            _ when SqlExpressionTranslator.IsTemporalExpression(body) => [Selection(body, "value", aliases, transparentAliases, parameters)],
            NewExpression @new => @new.Arguments.Select((a, i) =>
                Selection(a, @new.Members?[i].Name ?? "value", aliases, transparentAliases, parameters)).ToArray(),
            MemberInitExpression init => init.Bindings.OfType<MemberAssignment>()
                .Select(b => Selection(b.Expression, b.Member.Name, aliases, transparentAliases, parameters)).ToArray(),
            MemberExpression member => [Selection(member, member.Member.Name, aliases, transparentAliases, parameters)],
            _ => throw new UnsupportedQueryExpressionException($"Projection expression '{body}' is not supported.")
        };
    }

    private static string Selection(
        Expression expression,
        string outputName,
        IReadOnlyDictionary<ParameterExpression, (EntityModel Model, string Alias)> aliases,
        IReadOnlyDictionary<(ParameterExpression Parameter, string MemberName), (EntityModel Model, string Alias)>? transparentAliases = null,
        ParameterBag? parameters = null)
    {
        return $"{TranslateMember(expression, aliases, transparentAliases, parameters)} AS {Identifier.Quote(outputName)}";
    }

    private static string TranslateMember(
        Expression expression,
        IReadOnlyDictionary<ParameterExpression, (EntityModel Model, string Alias)> aliases,
        IReadOnlyDictionary<(ParameterExpression Parameter, string MemberName), (EntityModel Model, string Alias)>? transparentAliases = null,
        ParameterBag? parameters = null)
    {
        expression = StripConvert(expression);
        if (parameters is not null && aliases.Count > 0 && SqlExpressionTranslator.IsTemporalExpression(expression))
        {
            var target = aliases.Values.First();
            return new SqlExpressionTranslator(target.Model, parameters, target.Alias, aliases).TranslateScalar(expression);
        }

        if (parameters is not null && aliases.Count > 0 && expression is MethodCallExpression call &&
            call.Method.DeclaringType == typeof(Queryable) &&
            call.Method.Name is nameof(Queryable.LongCount) or nameof(Queryable.Count) or nameof(Queryable.Sum)
                or nameof(Queryable.Min) or nameof(Queryable.Max) or nameof(Queryable.Average))
        {
            var target = aliases.Values.First();
            var translator = new SqlExpressionTranslator(
                target.Model,
                parameters,
                target.Alias,
                aliases,
                allowNonNullableAggregateProjection: true);
            return translator.TranslateScalar(expression);
        }

        return TranslateSqlScalar(
            expression,
            member => ResolveMappedMemberSql(member, aliases, transparentAliases),
            allowDateTimeConstructor: false);
    }

    private static IReadOnlyDictionary<(ParameterExpression Parameter, string MemberName), (EntityModel Model, string Alias)> ReadTransparentAliases(
        LambdaExpression groupResultSelector,
        ParameterExpression transparentParameter,
        EntityModel outerModel,
        string outerAlias)
    {
        var result = new Dictionary<(ParameterExpression Parameter, string MemberName), (EntityModel Model, string Alias)>();
        if (groupResultSelector.Body is not NewExpression @new || @new.Members is null)
        {
            return result;
        }

        for (var i = 0; i < @new.Arguments.Count; i++)
        {
            if (@new.Arguments[i] == groupResultSelector.Parameters[0])
            {
                result[(transparentParameter, @new.Members[i].Name)] = (outerModel, outerAlias);
            }
        }

        return result;
    }

    private static string TranslateSingleMember(Expression expression, ParameterExpression parameter, EntityModel model, string alias)
    {
        return TranslateSqlScalar(
            expression,
            member => ResolveMappedMemberSql(
                member,
                new Dictionary<ParameterExpression, (EntityModel Model, string Alias)>
                {
                    [parameter] = (model, alias)
                },
                transparentAliases: null),
            allowDateTimeConstructor: false);
    }

    private static GroupKeySql ReadGroupKeySql(Expression expression, ParameterExpression parameter, EntityModel model, string alias, ParameterBag parameters)
    {
        expression = StripConvert(expression);
        string TranslateKey(Expression key) => SqlExpressionTranslator.IsTemporalExpression(key)
            ? new SqlExpressionTranslator(model, parameters, alias,
                new Dictionary<ParameterExpression, (EntityModel, string)> { [parameter] = (model, alias) }).TranslateScalar(key)
            : TranslateSingleMember(key, parameter, model, alias);

        if (expression is NewExpression @new && !SqlExpressionTranslator.IsTemporalExpression(@new))
        {
            var columns = new List<string>(@new.Arguments.Count);
            var namedColumns = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < @new.Arguments.Count; i++)
            {
                var memberName = @new.Members?[i].Name
                    ?? throw new UnsupportedQueryExpressionException("Multi-key GroupBy requires named key members.");
                var memberSql = TranslateKey(@new.Arguments[i]);
                columns.Add(memberSql);
                namedColumns[memberName] = memberSql;
            }

            return new GroupKeySql(columns, namedColumns);
        }

        var keySql = TranslateKey(expression);
        return new GroupKeySql([keySql], new Dictionary<string, string>(StringComparer.Ordinal));
    }

    private static bool IsScalarGroupProjection(Expression body) =>
        StripConvert(body) is not (NewExpression or MemberInitExpression);

    private static IReadOnlyList<GroupProjection> ReadGroupSelections(
        Expression body,
        ParameterExpression groupParameter,
        GroupKeySql keySql,
        EntityModel model,
        string alias)
    {
        if (body is MemberInitExpression init)
        {
            return init.Bindings
                .OfType<MemberAssignment>()
                .Select(b => GroupSelection(b.Expression, b.Member.Name, groupParameter, keySql, model, alias))
                .ToArray();
        }

        if (body is not NewExpression @new)
        {
            if (StripConvert(body) is MethodCallExpression aggregate &&
                aggregate.Method.DeclaringType == typeof(Enumerable) &&
                aggregate.Method.Name is nameof(Enumerable.Count) or nameof(Enumerable.LongCount) &&
                aggregate.Arguments.Count == 1 && aggregate.Arguments[0] == groupParameter)
            {
                return [GroupSelection(aggregate, "value", groupParameter, keySql, model, alias)];
            }

            throw new UnsupportedQueryExpressionException(
                "GroupBy projection must select a DTO or a supported scalar aggregate.");
        }

        return @new.Arguments
            .Select((argument, i) => GroupSelection(
                argument,
                @new.Members?[i].Name ?? "value",
                groupParameter,
                keySql,
                model,
                alias))
            .ToArray();
    }

    private static GroupProjection GroupSelection(
        Expression argument,
        string outputName,
        ParameterExpression groupParameter,
        GroupKeySql keySql,
        EntityModel model,
        string alias)
    {
        argument = StripConvert(argument);
        if (argument is MemberExpression { Member.Name: "Key", Expression: var target } &&
            target == groupParameter)
        {
            if (keySql.Columns.Count != 1)
            {
                throw new UnsupportedQueryExpressionException("Project individual key members for multi-key GroupBy.");
            }

            return new GroupProjection(outputName, keySql.Columns[0]);
        }

        if (argument is MemberExpression keyMember &&
            keyMember.Expression is MemberExpression { Member.Name: "Key", Expression: var keyTarget } &&
            keyTarget == groupParameter &&
            keySql.NamedColumns.TryGetValue(keyMember.Member.Name, out var keyColumn))
        {
            return new GroupProjection(outputName, keyColumn);
        }

        if (argument is MethodCallExpression aggregate)
        {
            return new GroupProjection(outputName, TranslateAggregate(aggregate, model, alias));
        }

        if (ContainsGroupReference(argument, groupParameter))
        {
            return new GroupProjection(outputName, TranslateGroupScalar(argument, groupParameter, keySql));
        }

        throw new UnsupportedQueryExpressionException($"GroupBy projection '{argument}' is not supported.");
    }

    private static bool ContainsGroupReference(Expression expression, ParameterExpression groupParameter)
    {
        expression = StripConvert(expression);

        return expression switch
        {
            MemberExpression member when member.Expression == groupParameter => true,
            MemberExpression member => member.Expression is not null && ContainsGroupReference(member.Expression, groupParameter),
            BinaryExpression binary => ContainsGroupReference(binary.Left, groupParameter) || ContainsGroupReference(binary.Right, groupParameter),
            NewExpression @new => @new.Arguments.Any(argument => ContainsGroupReference(argument, groupParameter)),
            UnaryExpression unary => ContainsGroupReference(unary.Operand, groupParameter),
            _ => false
        };
    }

    private static string TranslateGroupScalar(Expression expression, ParameterExpression groupParameter, GroupKeySql keySql)
    {
        return TranslateSqlScalar(
            expression,
            member => ResolveGroupKeyMemberSql(member, groupParameter, keySql),
            allowDateTimeConstructor: true);
    }

    private readonly record struct ScalarMember(string Sql, string? TypeName = null);

    private static ScalarMember? ResolveMappedMemberSql(
        MemberExpression member,
        IReadOnlyDictionary<ParameterExpression, (EntityModel Model, string Alias)> aliases,
        IReadOnlyDictionary<(ParameterExpression Parameter, string MemberName), (EntityModel Model, string Alias)>? transparentAliases)
    {
        if (member.Expression is ParameterExpression parameter && aliases.TryGetValue(parameter, out var target))
        {
            var column = target.Model.GetColumn(member.Member.Name);
            return new ScalarMember($"{target.Alias}.{Identifier.Quote(column.ColumnName)}", column.TypeName);
        }

        if (member.Expression is MemberExpression transparentMember &&
            transparentMember.Expression is ParameterExpression transparentParameter &&
            transparentAliases is not null &&
            transparentAliases.TryGetValue((transparentParameter, transparentMember.Member.Name), out var transparentTarget))
        {
            var column = transparentTarget.Model.GetColumn(member.Member.Name);
            return new ScalarMember($"{transparentTarget.Alias}.{Identifier.Quote(column.ColumnName)}", column.TypeName);
        }

        return null;
    }

    private static ScalarMember? ResolveGroupKeyMemberSql(MemberExpression member, ParameterExpression groupParameter, GroupKeySql keySql)
    {
        if (member.Expression == groupParameter && member.Member.Name == "Key")
        {
            if (keySql.Columns.Count != 1)
            {
                throw new UnsupportedQueryExpressionException("Project individual key members for multi-key GroupBy.");
            }

            return new ScalarMember(keySql.Columns[0]);
        }

        if (member.Expression is MemberExpression { Member.Name: "Key", Expression: var keyTarget } &&
            keyTarget == groupParameter &&
            keySql.NamedColumns.TryGetValue(member.Member.Name, out var keyColumn))
        {
            return new ScalarMember(keyColumn);
        }

        return null;
    }

    private static string TranslateSqlScalar(
        Expression expression,
        Func<MemberExpression, ScalarMember?> memberResolver,
        bool allowDateTimeConstructor)
    {
        expression = StripConvert(expression);

        if (expression is MemberExpression member)
        {
            if (memberResolver(member) is { } resolvedMember)
            {
                return resolvedMember.Sql;
            }

            if (TryTranslateTemporalMember(member, memberResolver, out var temporalSql))
            {
                return temporalSql;
            }

            if (TryTranslateEvaluatedLiteral(member, out var literalSql))
            {
                return literalSql;
            }

            throw new UnsupportedQueryExpressionException($"Only direct mapped member access is supported here. Expression: '{expression}'.");
        }

        if (expression is BinaryExpression binary && IsSupportedArithmeticOperator(binary.NodeType))
        {
            var left = TranslateSqlScalar(binary.Left, memberResolver, allowDateTimeConstructor);
            var right = TranslateSqlScalar(binary.Right, memberResolver, allowDateTimeConstructor);
            return $"({left} {ArithmeticOperator(binary.NodeType)} {right})";
        }

        if (allowDateTimeConstructor && expression is NewExpression @new && IsThreePartDateTimeConstructor(@new))
        {
            var year = TranslateSqlScalar(@new.Arguments[0], memberResolver, allowDateTimeConstructor);
            var month = TranslateSqlScalar(@new.Arguments[1], memberResolver, allowDateTimeConstructor);
            var day = TranslateSqlScalar(@new.Arguments[2], memberResolver, allowDateTimeConstructor);
            return $"make_timestamp({year}, {month}, {day}, 0, 0, 0)";
        }

        if (allowDateTimeConstructor && expression is NewExpression dateTimeOffsetNew && IsUtcDateTimeOffsetConstructor(dateTimeOffsetNew))
        {
            var year = TranslateSqlScalar(dateTimeOffsetNew.Arguments[0], memberResolver, allowDateTimeConstructor);
            var month = TranslateSqlScalar(dateTimeOffsetNew.Arguments[1], memberResolver, allowDateTimeConstructor);
            var day = TranslateSqlScalar(dateTimeOffsetNew.Arguments[2], memberResolver, allowDateTimeConstructor);
            var hour = TranslateSqlScalar(dateTimeOffsetNew.Arguments[3], memberResolver, allowDateTimeConstructor);
            var minute = TranslateSqlScalar(dateTimeOffsetNew.Arguments[4], memberResolver, allowDateTimeConstructor);
            var second = TranslateSqlScalar(dateTimeOffsetNew.Arguments[5], memberResolver, allowDateTimeConstructor);
            return $"make_timestamptz({year}, {month}, {day}, {hour}, {minute}, {second}, 'UTC')";
        }

        if (expression is ConstantExpression constant && TryFormatLiteral(constant.Value, out var constantSql))
        {
            return constantSql;
        }

        throw new UnsupportedQueryExpressionException($"Expression '{expression}' is not supported here.");
    }

    private static bool TryTranslateTemporalMember(
        MemberExpression member,
        Func<MemberExpression, ScalarMember?> memberResolver,
        [NotNullWhen(true)] out string? sql)
    {
        sql = null;
        if (member.Expression is null)
        {
            return false;
        }

        var effectiveType = Nullable.GetUnderlyingType(member.Expression.Type) ?? member.Expression.Type;
        if (effectiveType != typeof(DateTime) && effectiveType != typeof(DateTimeOffset))
        {
            return false;
        }

        var source = member.Expression is MemberExpression mapped ? memberResolver(mapped) : null;
        var sourceSql = source?.Sql ?? TranslateSqlScalar(member.Expression, memberResolver, allowDateTimeConstructor: false);
        // timestamptz uses the session calendar unless we explicitly select UTC.
        var useUtc = !PostgresTypeMapper.IsTimestampWithoutTimeZone(source?.TypeName);
        var calendar = useUtc ? $"{sourceSql} AT TIME ZONE 'UTC'" : sourceSql;
        sql = member.Member.Name switch
        {
            nameof(DateTime.Date) when useUtc => $"date_trunc('day', {calendar}) AT TIME ZONE 'UTC'",
            nameof(DateTime.Date) => $"date_trunc('day', {calendar})",
            nameof(DateTime.Year) => $"extract(year from {calendar})::int",
            nameof(DateTime.Month) => $"extract(month from {calendar})::int",
            nameof(DateTime.Day) => $"extract(day from {calendar})::int",
            _ => null
        };
        return sql is not null;
    }

    private static bool TryTranslateEvaluatedLiteral(MemberExpression member, [NotNullWhen(true)] out string? sql)
    {
        sql = null;
        try
        {
            return TryFormatLiteral(ExpressionValueReader.Read(member), out sql);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryFormatLiteral(object? value, [NotNullWhen(true)] out string? sql)
    {
        sql = value switch
        {
            int intValue => intValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
            long longValue => longValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
            short shortValue => shortValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
            byte byteValue => byteValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
            decimal decimalValue => decimalValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
            double doubleValue => doubleValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
            float floatValue => floatValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => null
        };

        return sql is not null;
    }

    private static bool IsSupportedArithmeticOperator(ExpressionType nodeType)
    {
        return nodeType is ExpressionType.Add or ExpressionType.Subtract or ExpressionType.Multiply or ExpressionType.Divide;
    }

    private static string ArithmeticOperator(ExpressionType nodeType)
    {
        return nodeType switch
        {
            ExpressionType.Add => "+",
            ExpressionType.Subtract => "-",
            ExpressionType.Multiply => "*",
            ExpressionType.Divide => "/",
            _ => throw new UnsupportedQueryExpressionException($"Arithmetic operator '{nodeType}' is not supported.")
        };
    }

    private static bool IsThreePartDateTimeConstructor(NewExpression @new)
    {
        return @new.Constructor?.DeclaringType == typeof(DateTime) && @new.Arguments.Count == 3;
    }

    private static bool IsUtcDateTimeOffsetConstructor(NewExpression @new)
    {
        if (@new.Constructor?.DeclaringType != typeof(DateTimeOffset) || @new.Arguments.Count != 7)
        {
            return false;
        }

        if (@new.Arguments[6] is not MemberExpression member || member.Member.Name != nameof(TimeSpan.Zero))
        {
            return false;
        }

        return member.Expression is null && member.Member.DeclaringType == typeof(TimeSpan);
    }

    private static string TranslateAggregate(MethodCallExpression aggregate, EntityModel model, string alias)
    {
        if ((aggregate.Method.Name is nameof(PostgresAggregateExtensions.CountDistinct)
            or nameof(PostgresAggregateExtensions.LongCountDistinct)) &&
            aggregate.Arguments.Count == 2)
        {
            var lambda = UnquoteLambda(aggregate.Arguments[1]);
            var memberSql = TranslateSingleMember(lambda.Body, lambda.Parameters[0], model, alias);
            return $"count(distinct {memberSql})";
        }

        if (aggregate.Method.Name == nameof(PostgresAggregateExtensions.ArrayAgg) && aggregate.Arguments.Count == 2)
        {
            var lambda = UnquoteLambda(aggregate.Arguments[1]);
            var memberSql = TranslateSingleMember(lambda.Body, lambda.Parameters[0], model, alias);
            return $"array_agg({memberSql})";
        }

        if (aggregate.Method.Name == nameof(PostgresAggregateExtensions.JsonbAgg) && aggregate.Arguments.Count == 2)
        {
            var lambda = UnquoteLambda(aggregate.Arguments[1]);
            var memberSql = TranslateSingleMember(lambda.Body, lambda.Parameters[0], model, alias);
            return $"jsonb_agg({memberSql})::text";
        }

        var functionName = aggregate.Method.Name switch
        {
            nameof(Enumerable.Count) => "count",
            nameof(Enumerable.LongCount) => "count",
            nameof(Enumerable.Sum) => "sum",
            nameof(Enumerable.Min) => "min",
            nameof(Enumerable.Max) => "max",
            nameof(Enumerable.Average) => "avg",
            _ => throw new UnsupportedQueryExpressionException($"Aggregate '{aggregate.Method.Name}' is not supported.")
        };

        if (functionName == "count" && aggregate.Arguments.Count == 1)
        {
            return "count(*)";
        }

        if (aggregate.Arguments.Count == 2)
        {
            var lambda = UnquoteLambda(aggregate.Arguments[1]);
            var memberSql = TranslateSingleMember(lambda.Body, lambda.Parameters[0], model, alias);
            return $"{functionName}({memberSql})";
        }

        throw new UnsupportedQueryExpressionException($"Aggregate '{aggregate.Method.Name}' shape is not supported.");
    }

    private static int ReadInt(Expression expression)
    {
        if (expression is ConstantExpression { Value: int value })
        {
            return value;
        }

        var evaluated = ExpressionValueReader.Read(expression);
        return evaluated is int valueFromExpression
            ? valueFromExpression
            : throw new UnsupportedQueryExpressionException("Skip/Take require integer values.");
    }

    private static string Operator(ExpressionType nodeType)
    {
        return nodeType switch
        {
            ExpressionType.Equal => "=",
            ExpressionType.NotEqual => "<>",
            ExpressionType.GreaterThan => ">",
            ExpressionType.GreaterThanOrEqual => ">=",
            ExpressionType.LessThan => "<",
            ExpressionType.LessThanOrEqual => "<=",
            ExpressionType.AndAlso => "AND",
            ExpressionType.OrElse => "OR",
            ExpressionType.Add => "+",
            ExpressionType.Subtract => "-",
            _ => throw new UnsupportedQueryExpressionException($"Binary operator '{nodeType}' is not supported.")
        };
    }

    private sealed class PostProjectionQuery
    {
        public List<LambdaExpression> Predicates { get; } = [];

        public List<OrderingModel> Orderings { get; } = [];

        public int? Skip { get; set; }

        public int? Take { get; set; }

        public bool HasPostOperation => Predicates.Count > 0 || Orderings.Count > 0 || Skip is not null || Take is not null;

        public bool HasDistinct { get; private set; }

        public bool IsOnlyDistinct => HasDistinct && !HasPostOperation;

        private bool HasPaging { get; set; }

        private bool HasSkip { get; set; }

        private bool HasTake { get; set; }

        private bool HasPrimaryOrdering { get; set; }

        public void AddPredicate(LambdaExpression predicate)
        {
            if (HasPaging)
            {
                throw new UnsupportedQueryExpressionException(
                    "Where after Skip or Take on a projection is not supported because it changes query semantics.");
            }

            Predicates.Add(predicate);
        }

        public void AddDistinct()
        {
            if (HasDistinct)
            {
                throw new UnsupportedQueryExpressionException(
                    "Multiple Distinct operations after a projection are not supported.");
            }

            if (HasPaging)
            {
                throw new UnsupportedQueryExpressionException(
                    "Distinct after Skip or Take on a projection is not supported because it changes query semantics.");
            }

            HasDistinct = true;
        }

        public void AddOrdering(LambdaExpression selector, bool descending, bool primary)
        {
            if (HasPaging)
            {
                throw new UnsupportedQueryExpressionException(
                    "OrderBy after Skip or Take on a projection is not supported because it changes query semantics.");
            }

            if (primary && HasPrimaryOrdering)
            {
                throw new UnsupportedQueryExpressionException(
                    "Multiple OrderBy operations after a projection are not supported; use ThenBy for secondary ordering.");
            }

            HasPrimaryOrdering |= primary;
            Orderings.Add(new OrderingModel(selector, descending));
        }

        public void AddSkip(int value)
        {
            if (HasPaging || HasSkip)
            {
                throw new UnsupportedQueryExpressionException(
                    "Multiple or reordered Skip operations after a projection are not supported.");
            }

            HasPaging = true;
            HasSkip = true;
            Skip = value;
        }

        public void AddTake(int value)
        {
            if (HasTake || (HasPaging && !HasSkip))
            {
                throw new UnsupportedQueryExpressionException(
                    "Multiple or reordered Take operations after a projection are not supported.");
            }

            HasPaging = true;
            HasTake = true;
            Take = value;
        }

    }

    private sealed record GroupKeySql(
        IReadOnlyList<string> Columns,
        IReadOnlyDictionary<string, string> NamedColumns);

    private sealed record GroupProjection(string OutputName, string Sql);

    private sealed record GroupByBuildResult(
        string CommandText,
        ParameterBag Parameters,
        IReadOnlyDictionary<string, string> ProjectionSql);

    private sealed record ProjectionRoot(
        Expression SourceExpression,
        LambdaExpression? Selector,
        AutoProjectionExpression? AutoProjection);

    private sealed class ProjectedSqlExpressionTranslator : ExpressionVisitor
    {
        private readonly ParameterBag _parameters;
        private readonly string _alias;
        private readonly IReadOnlyDictionary<string, string>? _projectionSql;
        private readonly string? _scalarProjectionName;
        private readonly Stack<string> _sql = new();
        private ParameterExpression? _projectionParameter;

        public ProjectedSqlExpressionTranslator(
            ParameterBag parameters,
            string alias = "g",
            IReadOnlyDictionary<string, string>? projectionSql = null,
            string? scalarProjectionName = null)
        {
            _parameters = parameters;
            _alias = alias;
            _projectionSql = projectionSql;
            _scalarProjectionName = scalarProjectionName;
        }

        public string TranslatePredicate(LambdaExpression expression)
        {
            _projectionParameter = expression.Parameters[0];
            Visit(expression.Body);
            return _sql.Pop();
        }

        public string TranslateMember(LambdaExpression expression)
        {
            _projectionParameter = expression.Parameters[0];
            Visit(expression.Body);
            return _sql.Pop();
        }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (node == _projectionParameter && _scalarProjectionName is not null)
            {
                _sql.Push($"{_alias}.{Identifier.Quote(_scalarProjectionName)}");
                return node;
            }

            return base.VisitParameter(node);
        }

        protected override Expression VisitBinary(BinaryExpression node)
        {
            if (node.NodeType is ExpressionType.AndAlso or ExpressionType.OrElse)
            {
                Visit(node.Left);
                var left = _sql.Pop();
                Visit(node.Right);
                var right = _sql.Pop();
                _sql.Push($"({left} {Operator(node.NodeType)} {right})");
                return node;
            }

            if (IsNullConstant(node.Right) || TryReadNull(node.Right))
            {
                Visit(node.Left);
                var left = _sql.Pop();
                _sql.Push(node.NodeType == ExpressionType.Equal ? $"{left} IS NULL" : $"{left} IS NOT NULL");
                return node;
            }

            if (IsNullConstant(node.Left) || TryReadNull(node.Left))
            {
                Visit(node.Right);
                var right = _sql.Pop();
                _sql.Push(node.NodeType == ExpressionType.Equal ? $"{right} IS NULL" : $"{right} IS NOT NULL");
                return node;
            }

            Visit(node.Left);
            var sqlLeft = _sql.Pop();
            Visit(node.Right);
            var sqlRight = _sql.Pop();
            _sql.Push($"({sqlLeft} {Operator(node.NodeType)} {sqlRight})");
            return node;
        }

        protected override Expression VisitUnary(UnaryExpression node)
        {
            if (node.NodeType == ExpressionType.Not)
            {
                Visit(node.Operand);
                _sql.Push($"NOT ({_sql.Pop()})");
                return node;
            }

            if (node.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked)
            {
                Visit(node.Operand);
                return node;
            }

            return base.VisitUnary(node);
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Expression == _projectionParameter)
            {
                if (_scalarProjectionName is not null)
                {
                    if (node.Member.Name == "Length")
                    {
                        _sql.Push($"length({_alias}.{Identifier.Quote(_scalarProjectionName)})");
                        return node;
                    }

                    throw new UnsupportedQueryExpressionException(
                        $"Member '{node.Member.Name}' is not supported on a scalar projection.");
                }

                if (_projectionSql is not null && _projectionSql.TryGetValue(node.Member.Name, out var projectionSql))
                {
                    _sql.Push(projectionSql);
                }
                else
                {
                    _sql.Push($"{_alias}.{Identifier.Quote(node.Member.Name)}");
                }

                return node;
            }

            if (node.Member.Name == "Length" && node.Expression is not null)
            {
                Visit(node.Expression);
                _sql.Push($"length({_sql.Pop()})");
                return node;
            }

            var value = ExpressionValueReader.Read(node);
            _sql.Push(_parameters.Add(value));
            return node;
        }

        protected override Expression VisitConstant(ConstantExpression node)
        {
            _sql.Push(_parameters.Add(node.Value));
            return node;
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (ContainsSqlTranslation.IsCollectionContains(node))
            {
                var source = node.Object ?? node.Arguments[0];
                Visit(node.Arguments[^1]);
                _sql.Push(ContainsSqlTranslation.TranslateLocal(source, _sql.Pop(), _parameters));
                return node;
            }

            if (node.Method.DeclaringType == typeof(string) &&
                node.Method.Name == nameof(string.IsNullOrEmpty) &&
                node.Arguments.Count == 1)
            {
                Visit(node.Arguments[0]);
                var value = _sql.Pop();
                _sql.Push($"({value} IS NULL OR {value} = '')");
                return node;
            }

            if (node.Method.DeclaringType == typeof(string) &&
                node.Method.Name == nameof(string.IsNullOrWhiteSpace) &&
                node.Arguments.Count == 1)
            {
                Visit(node.Arguments[0]);
                var value = _sql.Pop();
                _sql.Push($"({value} IS NULL OR btrim({value}) = '')");
                return node;
            }

            if (StringSqlTranslation.IsExactInstanceMethod(node, nameof(string.Contains), typeof(string)))
            {
                Visit(node.Object);
                var instance = _sql.Pop();
                var pattern = StringSqlTranslation.ReadLikePattern(node.Arguments[0], "%", "%");
                _sql.Push($"{instance} LIKE {_parameters.Add(pattern)} ESCAPE '\\'");
                return node;
            }

            if (StringSqlTranslation.IsExactInstanceMethod(node, nameof(string.StartsWith), typeof(string)))
            {
                Visit(node.Object);
                var instance = _sql.Pop();
                var pattern = StringSqlTranslation.ReadLikePattern(node.Arguments[0], "", "%");
                _sql.Push($"{instance} LIKE {_parameters.Add(pattern)} ESCAPE '\\'");
                return node;
            }

            if (node.Method.Name == nameof(string.Trim) && node.Object is not null && node.Arguments.Count == 0)
            {
                Visit(node.Object);
                _sql.Push($"btrim({_sql.Pop()})");
                return node;
            }

            if (node.Method.Name == nameof(string.TrimStart) && node.Object is not null && node.Arguments.Count == 0)
            {
                Visit(node.Object);
                _sql.Push($"ltrim({_sql.Pop()})");
                return node;
            }

            if (node.Method.Name == nameof(string.TrimEnd) && node.Object is not null && node.Arguments.Count == 0)
            {
                Visit(node.Object);
                _sql.Push($"rtrim({_sql.Pop()})");
                return node;
            }

            if (StringSqlTranslation.IsExactInstanceMethod(node, nameof(string.EndsWith), typeof(string)))
            {
                Visit(node.Object);
                var instance = _sql.Pop();
                var pattern = StringSqlTranslation.ReadLikePattern(node.Arguments[0], "%", "");
                _sql.Push($"{instance} LIKE {_parameters.Add(pattern)} ESCAPE '\\'");
                return node;
            }

            if (StringSqlTranslation.IsExactInstanceMethod(node, nameof(string.ToLower)))
            {
                Visit(node.Object);
                _sql.Push($"lower({_sql.Pop()})");
                return node;
            }

            if (StringSqlTranslation.IsExactInstanceMethod(node, nameof(string.ToUpper)))
            {
                Visit(node.Object);
                _sql.Push($"upper({_sql.Pop()})");
                return node;
            }

            throw new UnsupportedQueryExpressionException(
                $"Method call '{node.Method.DeclaringType?.Name}.{node.Method.Name}' is not supported after projection.");
        }

        private static bool IsNullConstant(Expression expression)
        {
            expression = StripConvert(expression);
            return expression is ConstantExpression { Value: null };
        }

        private static bool TryReadNull(Expression expression)
        {
            if (expression is MemberExpression { Expression: ParameterExpression })
            {
                return false;
            }

            try
            {
                return ExpressionValueReader.Read(expression) is null;
            }
            catch (UnsupportedQueryExpressionException)
            {
                return false;
            }
        }
    }

    [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2073",
        Justification = "This reflection fallback is limited to the current SQL-preview MVP. Production execution will use source-generated entity metadata.")]
    private static Type FindRootEntityType(Expression expression)
    {
        expression = StripQuote(expression);
        if (expression is ConstantExpression { Value: IQueryable queryable })
        {
            return queryable.ElementType;
        }

        if (expression is MethodCallExpression call && call.Arguments.Count > 0)
        {
            return FindRootEntityType(call.Arguments[0]);
        }

        throw new UnsupportedQueryExpressionException($"Cannot find query root for expression '{expression}'.");
    }

    private static EntityModel ResolveEntityModel(Expression expression)
    {
        expression = StripQuote(expression);
        if (expression is ConstantExpression { Value: IEntityModelSource source })
        {
            return source.Model;
        }

        if (expression is MethodCallExpression call && call.Arguments.Count > 0)
        {
            return ResolveEntityModel(call.Arguments[0]);
        }

        return EntityModel.For(FindRootEntityType(expression));
    }

    private static LambdaExpression UnquoteLambda(Expression expression)
    {
        expression = StripQuote(expression);
        return expression as LambdaExpression
            ?? throw new UnsupportedQueryExpressionException($"Expression '{expression}' is not a lambda.");
    }

    private static Expression StripQuote(Expression expression)
    {
        while (expression is UnaryExpression { NodeType: ExpressionType.Quote } unary)
        {
            expression = unary.Operand;
        }

        return expression;
    }

    private static Expression StripConvert(Expression expression)
    {
        while (expression.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked)
        {
            expression = ((UnaryExpression)expression).Operand;
        }

        return expression;
    }
}
