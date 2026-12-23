# Workflow automation

Workflows in [workflows](../workflows) schedule jobs and set permissions. Shared [actions](../actions) call the scripts here. Run the same commands from the repository root with Python 3.11 or later.

## Docker Desktop

After reviewing the [SQL container licences and requirements](../../build/local-certification.md), run both jobs locally with Linux x64 containers.

```sh
python -B .github/scripts/container_tests.py both --accept-sql-server-eula --accept-azure-sql-eula
```

Each job builds its own snapshot and removes its containers before result verification. CI runs the two jobs independently for parallel feedback.

## Automation checks

```sh
python -B -m unittest discover -s .github/scripts -p "test_*.py"
```

[Tests](tests) cover the automation itself, including rejected inputs, isolation, cleanup after failures and release checks. Shell tests need Linux and the real encryption round trips need age. The messaging library and its xUnit tests live in [src](../../src).
