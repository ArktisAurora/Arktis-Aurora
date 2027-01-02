---
paths:
  - "**/AssetRegistries.cs"
  - "**/Registry/Assets/**"
  - "**/*.registry.axml"
  - "**/*.assets.axml"
---

# Asset Registry — Key Facts

- `AssetRegistries` is a **type-indexed library of typed dictionaries** — each registry
  is a `Dictionary<TKey, TValue>` stored in two parallel lookups:
  - `library`: keyed by **value Type** (e.g. `typeof(AVulkanMesh)`)
  - `libraryByName`: keyed by **string name** (e.g. `"Meshes"`)
- Registry definitions are **XML-driven** — `Registry.registry.axml` declares each dictionary's
  name, key type, and value type; parsed at bootstrap via `ParseXML()`
- Type resolution uses `AnyXMLType.typeMap` with fallback to `AnyXMLType.FindType()`
  for engine-specific types
- Assets derive from `AbstractAsset`, which declares `Load(name, source)`
- Serializable types are auto-discovered via `[Serializable]` attribute + reflection,
  stored as `Dictionary<uint, Type>` with hashed IDs
