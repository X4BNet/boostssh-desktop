# Shared connection groups, version 1

SSH connections and Kubernetes profiles use one personal group catalog. A group
is the existing `ConnectionGroup` record with its stable UUID and `name`. There
is no Kubernetes-specific group type or `kube:` prefix on group references.
Groups belonging to shared vaults retain their vault scope. A personal profile
references groups from the personal catalog.

SSH keeps its existing `ConnectionGroupMembership` records and legacy `group`
fallback. Kubernetes stores a set of bare UUID strings in the profile's
`groupIds` field. Desktop profiles written before this field existed read as
ungrouped. A profile can belong to several groups and appears once in each
selected group. Group counts include both connection kinds. Ungrouped profiles
remain visible and searchable.

Group definitions use existing backup and Drive formats. A
[Kubernetes profile](../kubernetes/#portable-profiles) carries its own memberships
as a sorted JSON array encoded in the `groupIds` value. Earlier releases stored
these memberships only in the local cluster database.
Renaming a group preserves its UUID and all memberships. Deleting a definition
removes local memberships without deleting profiles or changing live sessions.
Missing selections must be rejected on save rather than recreating deleted groups.

## Name matching

When creating or migrating a group by name, remove leading and trailing code
units U+0000 through U+0020 and lowercase ASCII A through Z. Preserve all other
Unicode code units. This rule is locale independent and identical on Java and
.NET. Keep the existing spelling when reusing a group. Existing distinct catalog
IDs remain distinct even if their labels match. An explicitly selected UUID wins
over name matching; for a new name matching several personal groups, choose the
lexicographically smallest UUID.
An editor may instead reject an ambiguous name and ask for an explicit choice.
It must preserve an existing selected UUID and must not create an extra group to
resolve the ambiguity.

## Android local group migration

Migrate old `groups_local` definitions in ascending UUID order. Reuse a personal
catalog group with the same UUID and matching name first, then the first matching
personal name. Otherwise preserve the legacy UUID if it is available. On an ID
collision, derive a version-3 UUID from the MD5 digest of these UTF-8 bytes:

```text
BoostSSH Kubernetes group:{legacy UUID}:{attempt}
```

The attempt starts at 0 and increases until the UUID is available. This is a
stable display identity, not a security primitive. Tombstoned IDs are unavailable.
Persist new definitions before rewriting local profile and editor-draft
references. Rewrite references and retire the old catalog in one local
transaction. A crash between stores safely repeats name resolution on restart.
Do not recreate definitions after the legacy catalog has been retired.

[ConnectionGroups.json](ConnectionGroups.json) supplies synthetic catalog,
membership, normalization and migration cases. Its cluster IDs, group IDs and
SSH route ID match the [profile examples](../kubernetes/KubernetesProfiles.json).
