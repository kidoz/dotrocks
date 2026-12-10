using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using DotRocks.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace DotRocks.EntityFrameworkCore.Infrastructure;

[SuppressMessage(
    "Performance",
    "CA1812:Avoid uninstantiated internal classes",
    Justification = "The EF Core service provider constructs this internal service through dependency injection."
)]
internal sealed class DotRocksModelValidator(
    ModelValidatorDependencies dependencies,
    RelationalModelValidatorDependencies relationalDependencies
) : RelationalModelValidator(dependencies, relationalDependencies)
{
    public override void Validate(
        IModel model,
        IDiagnosticsLogger<DbLoggerCategory.Model.Validation> logger
    )
    {
        base.Validate(model, logger);

        foreach (IEntityType entityType in model.GetEntityTypes())
        {
            ValidateEntityType(entityType);
            ValidateTableShapeAnnotations(entityType);
        }

        // StarRocks has no sequences; an EF model cannot carry one meaningfully.
        foreach (ISequence sequence in model.GetSequences())
        {
            throw new NotSupportedException(
                $"DotRocks EF Core does not support sequence '{sequence.Name}'; StarRocks has no sequences. Generate the values in the application instead."
            );
        }

        ValidateSharedTableShapeAnnotations(model);

        foreach (IEntityType entityType in model.GetEntityTypes())
        {
            ValidateWritableTable(entityType);
        }
    }

    private static readonly string[] StoredProcedureAnnotationNames =
    [
        RelationalAnnotationNames.InsertStoredProcedure,
        RelationalAnnotationNames.UpdateStoredProcedure,
        RelationalAnnotationNames.DeleteStoredProcedure,
    ];

    private static void ValidateWritableTable(IEntityType entityType)
    {
        IKey? primaryKey = entityType.FindPrimaryKey();
        string? tableName = entityType.GetTableName();
        if (primaryKey is null || tableName is null)
        {
            return;
        }

        IEntityType tableType = entityType.GetRootType();
        if (tableType.FindAnnotation(DotRocksAnnotationNames.KeyModel) is null)
        {
            tableType = entityType;
        }
        DotRocksTableKeyModel? keyModel = DotRocksTableShapeAnnotations.CoerceKeyModel(
            tableType.FindAnnotation(DotRocksAnnotationNames.KeyModel)?.Value
        );
        // Existing table mappings may supply only an EF key. Preserve that contract without
        // inferring migration annotations; validate the table shape when explicitly declared.
        if (keyModel is null)
        {
            return;
        }

        if (keyModel != DotRocksTableKeyModel.PrimaryKey)
        {
            throw new NotSupportedException(
                $"DotRocks EF Core writable entity type '{entityType.DisplayName()}' must map to a StarRocks PRIMARY KEY table; configure HasStarRocksPrimaryKey() or use HasNoKey() for a read-only mapping."
            );
        }

        string[]? keyColumns = DotRocksTableShapeAnnotations.CoerceColumnList(
            tableType.FindAnnotation(DotRocksAnnotationNames.KeyColumns)?.Value,
            "table key",
            entityType.DisplayName()
        );
        var table = StoreObjectIdentifier.Table(tableName, entityType.GetSchema());
        if (
            keyColumns is null
            || !primaryKey
                .Properties.Select(property => property.GetColumnName(table))
                .SequenceEqual(keyColumns, StringComparer.Ordinal)
        )
        {
            throw new NotSupportedException(
                $"DotRocks EF Core writable entity type '{entityType.DisplayName()}' must have EF primary key store columns matching the StarRocks PRIMARY KEY columns in the same order."
            );
        }
    }

    private static void ValidateEntityType(IEntityType entityType)
    {
        if (entityType.IsOwned())
        {
            throw new NotSupportedException(
                $"DotRocks EF Core does not support owned entity type '{entityType.DisplayName()}'."
            );
        }

        // A stored procedure mapping would only fail when a migration is produced, so refuse it
        // at model build time.
        // The mappings are read from their configuration annotations: the relational model, which
        // exposes them through public extensions, does not exist yet while the model is validated.
        foreach (string annotationName in StoredProcedureAnnotationNames)
        {
            if (entityType.FindAnnotation(annotationName)?.Value is IStoredProcedure procedure)
            {
                throw new NotSupportedException(
                    $"DotRocks EF Core does not support stored procedure '{procedure.Name}' mapped to entity type '{entityType.DisplayName()}'; SaveChanges cannot run stored procedures."
                );
            }
        }

        // Keyless entities are read-only query types; every write-safety rule below applies only
        // to keyed (writable) entities. Single-column and composite primary keys are both
        // supported — StarRocks PRIMARY KEY tables natively support multi-column keys, and the
        // update pipeline emits one condition per key column.
        IKey? primaryKey = entityType.FindPrimaryKey();
        if (primaryKey is null)
        {
            return;
        }

        string? mappingStrategy = entityType.GetMappingStrategy();
        if (
            entityType.BaseType is not null
            && mappingStrategy
                is RelationalAnnotationNames.TptMappingStrategy
                    or RelationalAnnotationNames.TpcMappingStrategy
        )
        {
            throw new NotSupportedException(
                $"DotRocks EF Core does not support writable '{mappingStrategy}' inheritance for entity type '{entityType.DisplayName()}'; use TPH inheritance on one PRIMARY KEY table or map independent entities."
            );
        }

        if (entityType.GetNavigations().Any() || entityType.GetSkipNavigations().Any())
        {
            throw new NotSupportedException(
                $"DotRocks EF Core writable entity type '{entityType.DisplayName()}' must contain scalar properties only; navigations are not supported."
            );
        }

        if (entityType.GetComplexProperties().Any())
        {
            throw new NotSupportedException(
                $"DotRocks EF Core writable entity type '{entityType.DisplayName()}' must contain scalar properties only; complex properties are not supported."
            );
        }

        // StarRocks enforces none of these, and the migration generator would otherwise have to
        // drop them from CREATE TABLE silently; reject them at model build time instead.
        if (entityType.GetKeys().Any(key => !key.IsPrimaryKey()))
        {
            throw CreateUnsupportedConstraintException(entityType, "alternate keys");
        }

        if (entityType.GetForeignKeys().Any())
        {
            throw CreateUnsupportedConstraintException(entityType, "foreign keys");
        }

        if (entityType.GetCheckConstraints().Any())
        {
            throw CreateUnsupportedConstraintException(entityType, "check constraints");
        }

        // Checked after the constraints above: EF creates an index for every foreign key, and
        // the foreign key is the clearer refusal. An index itself has no StarRocks equivalent
        // and could not be created by a migration.
        foreach (IIndex index in entityType.GetIndexes())
        {
            throw new NotSupportedException(
                $"DotRocks EF Core does not support index '{index.GetDatabaseName()}' on entity type '{entityType.DisplayName()}'; StarRocks has no equivalent of an EF index, so a migration could not create it."
            );
        }

        foreach (IProperty property in entityType.GetProperties())
        {
            ValidateProperty(entityType, property);
        }
    }

    private static NotSupportedException CreateUnsupportedConstraintException(
        IEntityType entityType,
        string kind
    ) =>
        new(
            $"DotRocks EF Core does not support {kind} on entity type '{entityType.DisplayName()}'; StarRocks does not enforce unique, check, or foreign-key constraints."
        );

    private static void ValidateProperty(IEntityType entityType, IProperty property)
    {
        if (property.IsConcurrencyToken)
        {
            throw new NotSupportedException(
                $"DotRocks EF Core does not support concurrency token property '{entityType.DisplayName()}.{property.Name}'."
            );
        }

        if (property.ValueGenerated != ValueGenerated.Never)
        {
            throw new NotSupportedException(
                $"DotRocks EF Core requires explicit non-generated values; configure property '{entityType.DisplayName()}.{property.Name}' with ValueGeneratedNever()."
            );
        }

        if (
            property.GetDefaultValueSql() is not null
            || property.GetComputedColumnSql() is not null
        )
        {
            throw new NotSupportedException(
                $"DotRocks EF Core does not support generated/default SQL for property '{entityType.DisplayName()}.{property.Name}'."
            );
        }

        Type clrType = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
        string? storeType = property.GetColumnType();
        if (
            clrType == typeof(byte[])
            || clrType == typeof(UInt128)
            || string.Equals(storeType, "varbinary", StringComparison.OrdinalIgnoreCase)
            || string.Equals(storeType, "binary", StringComparison.OrdinalIgnoreCase)
        )
        {
            throw new NotSupportedException(
                $"DotRocks EF Core does not support property type '{property.ClrType.Name}' for '{entityType.DisplayName()}.{property.Name}'."
            );
        }
    }

    private static void ValidateTableShapeAnnotations(IEntityType entityType)
    {
        string? tableName = entityType.GetTableName();
        if (tableName is null)
        {
            return;
        }

        var table = StoreObjectIdentifier.Table(tableName, entityType.GetSchema());
        HashSet<string> storeColumns = entityType
            .GetProperties()
            .Select(property => property.GetColumnName(table))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

        string target = entityType.DisplayName();
        foreach (DotRocksTableShapeAnnotation annotation in DotRocksTableShapeAnnotations.All)
        {
            object? value = entityType.FindAnnotation(annotation.Name)?.Value;
            if (value is null)
            {
                continue;
            }

            switch (annotation.ValueKind)
            {
                case DotRocksTableShapeValueKind.KeyModel:
                    _ = DotRocksTableShapeAnnotations.CoerceKeyModel(value);
                    break;
                case DotRocksTableShapeValueKind.ColumnList:
                    string[] columns = DotRocksTableShapeAnnotations.CoerceColumnList(
                        value,
                        annotation.Description,
                        target
                    )!;
                    if (annotation.ColumnsMustExist)
                    {
                        ValidateColumnsExist(columns, storeColumns, annotation.Description, target);
                    }

                    break;
                case DotRocksTableShapeValueKind.PositiveInt:
                    _ = DotRocksTableShapeAnnotations.CoercePositiveInt(
                        value,
                        annotation.Description,
                        target
                    );
                    break;
                case DotRocksTableShapeValueKind.Flag:
                    _ = DotRocksTableShapeAnnotations.CoerceFlag(
                        value,
                        annotation.Description,
                        target
                    );
                    break;
                case DotRocksTableShapeValueKind.PropertyMap:
                    _ = DotRocksTableShapeAnnotations.CoercePropertyMap(value, target);
                    break;
                default:
                    throw new UnreachableException(
                        $"Unknown table-shape annotation value kind '{annotation.ValueKind}'."
                    );
            }
        }
    }

    private static void ValidateColumnsExist(
        string[] columns,
        HashSet<string> storeColumns,
        string description,
        string target
    )
    {
        foreach (string column in columns)
        {
            if (!storeColumns.Contains(column))
            {
                throw new NotSupportedException(
                    $"DotRocks EF Core migrations cannot use unknown store column '{column}' in the StarRocks {description} clause for '{target}'."
                );
            }
        }
    }

    private static void ValidateSharedTableShapeAnnotations(IModel model)
    {
        foreach (
            IGrouping<(string? Schema, string Table), IEntityType> tableGroup in model
                .GetEntityTypes()
                .Where(entityType => entityType.GetTableName() is not null)
                .GroupBy(entityType => (entityType.GetSchema(), entityType.GetTableName()!))
        )
        {
            foreach (DotRocksTableShapeAnnotation annotation in DotRocksTableShapeAnnotations.All)
            {
                ValidateSharedTableAnnotation(tableGroup, annotation.Name);
            }
        }
    }

    private static void ValidateSharedTableAnnotation(
        IEnumerable<IEntityType> entityTypes,
        string annotationName
    )
    {
        IAnnotation? firstAnnotation = null;
        string? tableName = null;
        foreach (IEntityType entityType in entityTypes)
        {
            tableName ??= entityType.GetSchemaQualifiedTableName();
            IAnnotation? annotation = entityType.FindAnnotation(annotationName);
            if (annotation is null)
            {
                continue;
            }

            if (
                firstAnnotation is not null
                && !DotRocksAnnotationValues.AreEqual(firstAnnotation.Value, annotation.Value)
            )
            {
                throw new NotSupportedException(
                    $"DotRocks EF Core migrations do not support conflicting '{annotationName}' table-shape annotations on shared table '{tableName}'."
                );
            }

            firstAnnotation = annotation;
        }
    }
}
