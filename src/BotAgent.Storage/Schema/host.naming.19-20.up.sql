-- Owner: host.naming (ADR-0017 Phase 1). Migrate legacy primary env credential reference to BOTAGENT_API_KEY.
UPDATE model_providers
SET secret_key_ref = 'env:BOTAGENT_API_KEY'
WHERE secret_key_ref = 'env:QQCHAT_API_KEY';
