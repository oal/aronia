; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
ARN0001 | Aronia.Model | Error | Unsupported field type
ARN0002 | Aronia.Model | Error | Two types (or sites) share a key
ARN0005 | Aronia.Model | Error | Tree rule names a type that isn't a tree page
ARN0006 | Aronia.Model | Error | Component union has no component types
ARN0007 | Aronia.Model | Error | Field kind can't be indexed
ARN0008 | Aronia.Model | Error | Invalid key
ARN0009 | Aronia.Model | Error | Unsupported route pattern
ARN0010 | Aronia.Model | Error | A leaf page declares children
ARN0011 | Aronia.Model | Error | Content type has the wrong interface
ARN0012 | Aronia.Model | Error | Field has no representable default
ARN0013 | Aronia.Model | Error | Constraint doesn't apply to the field's kind
ARN0014 | Aronia.Model | Error | Invalid title field
ARN0015 | Aronia.Model | Error | Reserved field key
ARN0016 | Aronia.Model | Error | Content type can't be constructed
ARN0017 | Aronia.Model | Error | Invalid site declaration
ARN0018 | Aronia.Model | Warning | No content model declared
ARN0019 | Aronia.Model | Error | More than one content model
ARN0020 | Aronia.Model | Error | Invalid reference target
ARN0021 | Aronia.Model | Error | Localization attribute doesn't apply
ARN0022 | Aronia.Model | Error | Invalid plain object type
ARN0023 | Aronia.Model | Warning | JsonElement field
ARN0024 | Aronia.Model | Error | Invalid enum type
ARN0025 | Aronia.Model | Error | Invalid computed property
ARN0026 | Aronia.Model | Error | Invalid singleton
ARN0027 | Aronia.Model | Error | Generated name collision
ARN0028 | Aronia.Model | Error | Personal data inside a component or object
ARN0029 | Aronia.Model | Error | Personal data sync can't scrub
ARN0030 | Aronia.Model | Error | Editor attribute doesn't apply
ARN0031 | Aronia.Model | Error | Invalid label translation
ARN0032 | Aronia.Model | Warning | Label translation missing
ARN0033 | Aronia.Model | Error | Stega doesn't apply
ARN0036 | Aronia.Model | Error | Invalid visibility
ARN0037 | Aronia.Model | Info | Type has no title field
ARN0038 | Aronia.Reading | Error | A query filters, sorts or counts on a field the engine refuses
ARN0039 | Aronia.Model | Error | Write mode doesn't apply
ARN0040 | Aronia.Model | Warning | A retired field or type is still needed
ARN0041 | Aronia.Model | Warning | A computed value has no rule where a field it reads has one
ARN0042 | Aronia.Model | Error | Invalid starting content
ARN0043 | Aronia.Model | Error | Invalid content model include
ARN0044 | Aronia.Model | Error | Content package error
ARN0045 | Aronia.Model | Error | Default attribute doesn't fit the field
ARN0046 | Aronia.Model | Error | Matched attribute doesn't apply
ARN0047 | Aronia.Model | Warning | An invariant item field is outside a matched list
ARN0048 | Aronia.Model | Error | Invalid content package setting
ARN0049 | Aronia.Model | Warning | Content package labels aren't packed
ARN0050 | Aronia.Model | Warning | A new field drops a base field's rule
ARN0051 | Aronia.Model | Error | A derived declaration hides a base field
ARN0052 | Aronia.Model | Warning | A constructor assigns a stored field
ARN0053 | Aronia.Model | Error | Target language mark doesn't apply
ARN0101 | Aronia.Catalog | Error | Operation has no handler
ARN0102 | Aronia.Catalog | Error | Operation has more than one handler
ARN0103 | Aronia.Catalog | Error | Two operations share a name
ARN0104 | Aronia.Catalog | Error | Operation doesn't implement IOperation<TResult>
ARN0105 | Aronia.Catalog | Error | Operation doesn't name its effect and scope
ARN0106 | Aronia.Catalog | Warning | An operation that writes asks for no permission
