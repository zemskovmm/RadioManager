# Engineering Rules Index

This index is a compact discovery projection for current Engineering Rules. Full rule documents are normative.

The `Rule` column contains stable `ENG-NNNN` identifiers only. Resolve each ID to exactly one current `.idd/engineering/ENG-NNNN.rule-*.md` file.

Next ID: ENG-0005

| Rule | Applicability | Applies when | Summary |
| --- | --- | --- | --- |
| ENG-0001 | Always | Every implementation task | C#/.NET, Blazor Server, Agent Framework, local Aspire and event-driven Azure cloud hosting |
| ENG-0002 | Always | Every implementation task | Azure Storage only: immutable Table records, leased Blob commit manifests, durable originals/work and rebuildable vectors |
| ENG-0003 | Always | Every implementation task | Specialised agent workflow and deterministic services |
| ENG-0004 | Conditional | Changing merge policy, production publication, qualification gates, deployment, access or release recovery | Automatic merges for trusted writers and verified image-only releases from main |
