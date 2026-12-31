# Garage avatar storage

Cantaro runs a single Garage node with `Garage/garage.toml` and the
`cantaro-garage-data` volume. The API reads `ConnectionStrings:avatars` for
the `cantaro-avatars` bucket. Keep the Compose project name and volume stable.
Back up the volume and its credentials together before upgrading Garage.

## Upgrade with the existing shared key

Cantaro sets `UseLegacySharedKey = true`. If the bucket already has grants,
the provisioner requires the original owner key. If the bucket has no grants,
the provisioner grants ownership to the configured shared key.

Keep all four values from the same installation. Local Aspire runs reuse the AppHost's
persisted user secrets. When moving a volume to another checkout or machine,
make sure the matching parameters are available before starting it.

For Compose, supply the saved values through Aspire parameters or the
generated Compose environment. The GitHub deployment workflow requires
these secrets in the `Production` environment before it connects to Docker.

| Aspire parameter | Compose variable | GitHub secret |
| --- | --- | --- |
| `garage-rpc-secret` | `GARAGE_RPC_SECRET` | `CANTARO_GARAGE_RPC_SECRET` |
| `garage-admin-token` | `GARAGE_ADMIN_TOKEN` | `CANTARO_GARAGE_ADMIN_TOKEN` |
| `garage-access-key-id` | `GARAGE_ACCESS_KEY_ID` | `CANTARO_GARAGE_ACCESS_KEY_ID` |
| `garage-secret-access-key` | `GARAGE_SECRET_ACCESS_KEY` | `CANTARO_GARAGE_SECRET_ACCESS_KEY` |

Aspire-generated credentials need no escaping. For custom S3 credentials
in published Compose templates, double each embedded double quote in the
access key ID or secret access key. Use raw values for local Aspire runs.

Only generate new secrets for an empty installation. Use independent random
values, with 32 bytes encoded as hex for the RPC secret, admin token and
secret access key, and `GK` followed by 12 random bytes encoded as hex for
the access key ID. Keep them in a secret store. Use the provisioner version
selected by the hosting package. The API waits for successful provisioning.

## Optional future migration to a dedicated bucket key

1. Back up the volume and credentials. Review every consumer of the shared
   key and the existing grants. Keep the RPC secret and admin token unchanged.
2. In a separate change, remove the shared key arguments from `AddGarage`,
   disable legacy mode and provide dedicated secret parameters to `AddBucket`
   for `avatars`. Persist the new pair and update the deployment inputs.
3. Only for the approved migration run, set `AllowNewKeysOnExistingBuckets = true`.
   This adds a read/write grant alongside the original owner grant.
4. Turn the flag off. Check an existing avatar, upload and retrieve a new
   one, then delete it. Retire the shared key separately after verifying that
   all consumers have switched.

See the [preview.8 migration guide](https://github.com/PatrickMatthiesen/Aspire.Hosting.Garage/blob/v0.1.0-preview.8/README.md#migrate-a-shared-key).
