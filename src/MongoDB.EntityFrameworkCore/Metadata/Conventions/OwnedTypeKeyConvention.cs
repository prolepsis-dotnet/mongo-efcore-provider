/* Copyright 2023-present MongoDB Inc.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 * http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using MongoDB.EntityFrameworkCore.Extensions;

namespace MongoDB.EntityFrameworkCore.Metadata.Conventions;

/// <summary>
/// Makes the key of an owned type from the foreign key to its owner that the model ended up with.
/// </summary>
/// <remarks>
/// EF Core gives an ownership a placeholder foreign key first and replaces it when the owner's key or a foreign key property
/// (<c>Line.OrderId</c>) is found. <see cref="PrimaryKeyDiscoveryConvention"/> makes the key when the ownership is created, so the key
/// can be left on the placeholder, which is 0 for every owner. This is put right when the model is finalized and not when the
/// foreign key changes, because a type can be owned for only a part of the time the model is being built (see
/// <see cref="OwnedTypeDemotion"/>), and a change to its key in that time also changes the relationship it has afterwards.
/// </remarks>
internal sealed class OwnedTypeKeyConvention : IModelFinalizingConvention
{
    /// <inheritdoc/>
    public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> context)
    {
        var newProperties = new HashSet<IConventionProperty>();

        // Owners come before what they own, because a new key gives the types owned by this one new foreign keys.
        foreach (var entityType in modelBuilder.Metadata.GetEntityTypes().Where(e => e.IsOwned()).OrderBy(OwnershipDepth).ToList())
        {
            MakeKeyFromOwnership(entityType, newProperties);
        }
    }

    private static int OwnershipDepth(IReadOnlyEntityType entityType)
        => entityType.FindOwnership() is { } ownership ? OwnershipDepth(ownership.PrincipalEntityType) + 1 : 0;

    private static void MakeKeyFromOwnership(IConventionEntityType entityType, HashSet<IConventionProperty> newProperties)
    {
        // An owned type that has a collection of its own is a document with its own _id.
        if (entityType.BaseType != null
            || entityType.IsDocumentRoot()
            || entityType.FindOwnership() is not { } ownership
            || entityType.FindPrimaryKey() is not { } primaryKey
            || primaryKey.GetConfigurationSource() != ConfigurationSource.Convention)
        {
            return;
        }

        var keyProperties = ownership.Properties.ToList();
        if (!ownership.IsUnique)
        {
            // Owned in a collection need their parent Id + an index
            var ordinalProperty = primaryKey.Properties.Count > 1 ? primaryKey.Properties[^1] : null;
            if (ordinalProperty == null || keyProperties.Contains(ordinalProperty))
            {
                ordinalProperty = entityType.Builder.CreateUniqueProperty(typeof(int), "Id", required: true)!.Metadata;
            }

            keyProperties.Add(ordinalProperty);
        }

        if (primaryKey.Properties.SequenceEqual(keyProperties))
        {
            return;
        }

        if (!ownership.IsUnique)
        {
            // The ordinal is not stored, but CamelCaseElementNameConvention does not recognize it while the key is on the placeholder,
            // and gives it a name. This takes precedence over a convention.
            keyProperties[^1].Builder.HasAnnotation(MongoAnnotationNames.ElementName, "", fromDataAnnotation: true);
        }

        // While the placeholder was the key, the real foreign key properties were stored like any other: Line.OrderId of the user's own
        // class, and shadow properties such as SeatRow. They stay stored, because queries and indexes in the database can use them.
        // The key properties of an owned type are otherwise left out of the document, as the placeholder now is.
        foreach (var property in ownership.Properties)
        {
            if (!primaryKey.Properties.Contains(property) && !newProperties.Contains(property))
            {
                property.Builder.HasAnnotation(MongoAnnotationNames.StoredOwnedTypeKey, true);
            }
        }

        // The types owned by this one that get a foreign key by convention, which has nothing but shadow properties so far.
        var nestedTypes = entityType.GetReferencingForeignKeys()
            .Where(k => k.IsOwnership
                && k.GetPropertiesConfigurationSource() is null or ConfigurationSource.Convention
                && k.Properties.All(p => p.IsShadowProperty()))
            .Select(k => k.DeclaringEntityType)
            .ToList();

        // Once the placeholder is gone, EF Core gives a shadow foreign key property the name it wanted first (SeatId instead of SeatId1),
        // which would also be its element name, and makes the keys of everything below again. It leaves a configured foreign key alone.
        if (ownership.GetPropertiesConfigurationSource() is null or ConfigurationSource.Convention)
        {
            ownership.Builder.HasForeignKey(ownership.Properties, fromDataAnnotation: true);
        }

        entityType.Builder.PrimaryKey(keyProperties);

        foreach (var nestedType in nestedTypes)
        {
            // EF Core has now looked for foreign key properties that match the new key, and uses the user's own Item.LineOrderId if there
            // is one. That has been ordinary data until now: as a foreign key its value would be replaced by the owner's.
            var nestedOwnership = nestedType.FindOwnership()!;
            var nestedProperties = keyProperties.Select(p => GetForeignKeyProperty(nestedOwnership, p)).ToList();
            newProperties.UnionWith(nestedProperties);
            nestedOwnership.Builder.HasForeignKey(nestedProperties, fromDataAnnotation: true);
        }
    }

    // The name is the one EF Core gives such a property. A property of that name that EF Core made for this foreign key is used again.
    private static IConventionProperty GetForeignKeyProperty(IConventionForeignKey ownership, IConventionProperty keyProperty)
    {
        var ownerName = ownership.PrincipalEntityType.ShortName();
        var name = keyProperty.Name.StartsWith(ownerName, StringComparison.OrdinalIgnoreCase)
            ? keyProperty.Name
            : ownerName + keyProperty.Name;
        var type = Nullable.GetUnderlyingType(keyProperty.ClrType) ?? keyProperty.ClrType;

        return ownership.DeclaringEntityType.FindProperty(name) is { } existing
            && existing.ClrType == type
            && existing.IsShadowProperty()
            && existing.GetConfigurationSource() == ConfigurationSource.Convention
            && !existing.IsNullable
            && existing.GetContainingForeignKeys().All(k => k == ownership)
                ? existing
                : ownership.DeclaringEntityType.Builder.CreateUniqueProperty(type, name, required: true)!.Metadata;
    }
}
