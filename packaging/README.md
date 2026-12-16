# Submitting MemZero to `microsoft/winget-pkgs`

## 1. Validate Locally
```powershell
winget validate --manifest packaging\winget
```

## 2. Submit Pull Request
1. Fork `https://github.com/microsoft/winget-pkgs`.
2. Create a branch (e.g., `mAFIABOY011.MemZero-4.0.0`).
3. Copy the three `.yaml` files from `packaging\winget\` into:
   `manifests/m/mAFIABOY011/MemZero/4.0.0/`
4. Commit, push to your fork, and open a PR against `microsoft/winget-pkgs:master` (or run `wingetcreate submit`).
