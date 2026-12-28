# Contributing to Warden

First off, thanks for taking the time to contribute! Please submit a PR with your suggested changes.

#### Building

Requires the [.NET 11 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/11.0).

```bash
git clone https://github.com/hawkinslabdev/warden.git
cd warden/Warden
dotnet restore Warden.slnx
dotnet watch --project src/Warden
```

Browse to `http://localhost:5000` to visit the site.

#### Testing sign-in

Requires an OIDC provider. The issuer must use `https`, or `http` on loopback.

1. Register `http://localhost:5000/auth/callback` as the redirect URI.
2. Start Warden with the provider's values:

   ```bash
   OIDC_ISSUER=https://idp.example.com \
   OIDC_CLIENT_ID=warden \
   OIDC_CLIENT_SECRET=secret \
   OIDC_ALLOWED_SUBJECTS=your-sub \
   dotnet watch --project src/Warden
   ```

3. Open `http://localhost:5000/auth/login`. Sign-in must end on `/admin`.
4. Sign out. `/admin` must require sign-in again.
