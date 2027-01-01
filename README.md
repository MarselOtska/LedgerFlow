# LedgerFlow

**Move money. Survive failure. Prove correctness.**

LedgerFlow is planned as an observable double-entry transaction engine built with .NET, PostgreSQL and RabbitMQ. It is an educational simulator: accounts are fictional, funds are simulated, and it must not be used for real money.

The question it sets out to answer: what happens when a payment succeeds, the server crashes before returning a response, and the client retries the same payment?

## Status

In development. The ledger itself works and is tested against a real PostgreSQL: accounts, idempotent transfers and reversals. There is no HTTP API or user interface to run yet.

| Part | State |
| --- | --- |
| Domain model: money, accounts, journals, transfer and reversal rules | Done, unit and property tested |
| PostgreSQL schema with database-enforced accounting rules | Done, integration tested |
| Idempotent transfers and reversals, retries, crash recovery | Done, integration and concurrency tested |
| HTTP API | Not started |
| Outbox publishing, RabbitMQ worker, reconciliation | Not started (outbox rows are already written with each transfer) |
| Web console and Failure Lab | Not started |
| Benchmarks, observability, deployment | Not started |

## What the domain model enforces

- Amounts are 64-bit integers in minor units with checked arithmetic. An overflow throws, and so does mixing currencies.
- A journal entry cannot be constructed unless it has at least two postings, every amount is positive, and debits equal credits in each currency.
- Customer accounts are liabilities and therefore credit-normal. The system funding account is an asset and debit-normal.
- A transfer is rejected if funds are insufficient, an account is frozen, or the currencies differ.
- A transfer never changes once posted. A correction is a new transfer that points at the original, and a reversal cannot itself be reversed.

## What the database enforces

The application is not trusted to keep the books straight. `src/LedgerFlow.Infrastructure/Database/Sql/ledger_rules.sql` does two things:

- Deferred triggers reject unbalanced journals and posted transfers without a matching journal. Another trigger rejects edits to posted history.
- The application's database role cannot write to accounts, balances, journals or postings. It can only call the functions that do, and a balance changes only in the function that appends its posting.

The database owner can still bypass both, which is why reconciliation is the next thing to be built.

## Build and test

Requires the .NET 10 SDK. The integration and concurrency tests start PostgreSQL in a container, so they also need Docker.

```sh
dotnet build LedgerFlow.slnx
dotnet test --project tests/LedgerFlow.UnitTests
dotnet test --project tests/LedgerFlow.IntegrationTests
dotnet test --project tests/LedgerFlow.ConcurrencyTests
```

The concurrency suite covers, among others, 100 simultaneous requests sharing one idempotency key (one transfer), 100 simultaneous transfers of 10 euros from an account holding 100 (ten succeed), and opposite-direction transfers between two accounts.

## Layout

- `src/LedgerFlow.Domain`: accounting rules, with no dependency on HTTP, the database or the broker
- `src/LedgerFlow.Application`: use cases, idempotency and the interfaces they need
- `src/LedgerFlow.Infrastructure`: PostgreSQL schema, migrations, sessions and retries
- `src/LedgerFlow.Contracts`: request and response types, problem details, versioned event payloads
- `tests`: unit, integration and concurrency suites

## License

[MIT](LICENSE)
