# Relationships and derived values

## Declaring an edge

Use SQL [declarations](SQL_DIALECT.md) or call AddForeignKey, DefineDerived or ConfigureRelations on the engine. ConfigureRelations publishes multiple keys, links and calculations as one schema change. For example, given Customers and Orders with the SQL columns below, an equivalent native declaration is

```csharp
db.ConfigureRelations([], [
    new ForeignKey("Buyer", "Orders", ["Customer"], "Customers", ["Id"])
], [
    new Derivation("Orders", "Total", Calculation.Multiply, "Amount", Right: "Qty"),
    new Derivation("Customers", "Lifetime", Calculation.Sum, "Total", "Buyer")
]);
```

Use canonical table and column names with the C# API. Constraint names are database-wide. Source fields and alternate keys are stored LATEST columns. Key tuples have 1–32 distinct fields with corresponding types and scales. A normal target must be a primary key or a declared unique tuple in the declared order. Any NULL component skips matching and tuple uniqueness (MATCH SIMPLE). NOT NULL applies independently. Use a unique source for one-to-one, an ordinary source for many-to-one, and a junction table with two foreign keys and a unique pair for many-to-many. The physical primary key remains a single field.

Integrity is checked against the complete candidate for each publication. A missing required target, ambiguous match or attempted rebind fails before publication. RESTRICT applies to referenced updates and deletes. Move or remove dependents first. A fresh assignment can establish a new link. Each previously bound effective input coordinate retains its target GTRI, so retracting a later assignment cannot transfer the old link to a replacement record with the same key.

## Reading a pinned graph

Call view.Related(source, name, cutoff, gold) to get an Endpoint and read its fields with endpoint.Read(column). Call view.Referencing(target, name, cutoff) for source GTRIs in ascending order. Cutoff and gold are optional. A historical cutoff uses the pinned knowledge and only navigates bindings established in that history. An assignment that never bound in approved state cannot fabricate a historical link. Ordinary SQL equality joins compare values and can match a reused business key.

| Policy | Endpoint |
| --- | --- |
| SNAPSHOT (default) | Read the target at the source snapshot and logical cutoff. |
| GOLD | Follow the original GTRI in the specified descendant gold view, defaulting to the receiver. SQL navigation supplies statement gold. A deleted target gives NULL. Materialized outputs remain frozen in each historical snapshot. |
| PINNED | Read the exact snapshot where the link was established. Keeping the same target preserves that pin. |
| BUSINESS_TIME | Match the source date against target intervals at the selected knowledge and cutoff. |

Business dates and bounds use unscaled signed integers in a common application-defined unit. The start is inclusive and required, the end exclusive and optionally unbounded (NULL). Overlap and empty intervals fail. A nullable relationship can start in a gap. An existing binding cannot be detached by deleting the target or shrinking its interval. Change the source date or key explicitly to move it.

## Materialization and diagnostics

A definition owns an unused LATEST output with no default or ETL grant. Replace it with a strictly higher version. The binder checks types, scale and direction and rejects calculation cycles and excessive recursion (128 active definitions). It orders dependencies before consumers. Computation uses checked Int64 arithmetic including scaled integer storage. Addition and subtraction preserve scale, multiplication adds scales. NULL propagates. COUNT counts non-null inputs and returns zero for an empty group. SUM, MIN and MAX skip NULL and return NULL for an empty group. LOOKUP reads a single endpoint.

The reference engine rebuilds candidate adjacency by scanning live rows. It compares reverse membership and input histories, propagates changes in dependency order and retains unchanged outputs. Moving a child invalidates both groups. A schema change forces full evaluation. Current reads use materialized values. Recompute performs a full graph evaluation and logical cutoffs also take this route. No derived output creates a source revision or amendment.

Provenance reports definition version and last calculation snapshot. Lineage enumerates direct dependencies including link fields, alternate keys, interval fields and pinned input views. IsStale follows these edges to stale ETL outputs and is conservative when several contributors own a field. RefreshedValues counts recalculated outputs for diagnostics. All retained snapshots and bindings use memory. See [storage](STORAGE_FORMAT.md) and [measurements](BENCHMARKS.md) for durability and costs.
