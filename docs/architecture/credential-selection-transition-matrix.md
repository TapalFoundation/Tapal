# Credential Selection Transition Matrix & Explicit Product Scope (`L1826`)

## Supported & Held Transition Routes

Every credential selection or transition in Tapal is evaluated against the immutable Codec Matrix without relaxing schema-v1/v2/v3 validation rules or inferring a fresh account incarnation from missing state (`AccountCredentialRegistryV1ObserverPolicy.ReconcileCredentialSelectionTransition`).

1. **`InitialSelection`**:
   - **Required Evidence:** Non-empty `AccountId`, `CandidateIncarnationId`, `CandidateProfileId`, `CandidateAuthKind`, and `CandidatePrincipalKey`, plus authenticated schema-2/registry configuration observation when present.
   - **Missing State Rule:** Absent existing registry rows never infer a clean fresh install if prior configuration mismatch or unverified key state exists.
2. **`ReconnectSameIdentity`**:
   - **Required Evidence:** Exact immutable equality between prior and candidate `AccountIncarnationId`, `ProfileId`, `AuthKind`, and `PrincipalKey`, plus matching prior-anchored transition witness digest/epoch.
   - **Fail-Closed Rule:** Any mismatch in incarnation, profile, auth kind, or principal returns `RequiresReviewedReselection = true`.
3. **`ProfileOrAuthChange`**:
   - **Required Evidence:** Explicit typed old and proposed profile/auth configuration snapshot plus prior-anchored transition evidence; never reuses prior credential silently.
4. **`UsernameOrPrincipalChange`**:
   - **Required Evidence:** Explicit typed old and proposed principal/username configuration snapshot plus prior-anchored transition evidence; never rebinds an existing incarnation automatically.
5. **`AccountRecreation`**:
   - **Required Evidence:** Fresh distinct `CandidateIncarnationId` (never equal to `ExistingIncarnationId`) and prior removal/retirement witness before allowing re-selection.
6. **`MergeRoute`**:
   - **Explicit Product Scope Disposition:** Merging credentials across distinct existing accounts is **explicitly unsupported** unless accompanied by explicit prior-anchored cross-record transition approval and separate source/target incarnations; automatic silent merge is permanently refused (`merge_route_unsupported_without_prior_anchor`).
