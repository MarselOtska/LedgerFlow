# LedgerFlow

**Move money. Survive failure. Prove correctness.**

LedgerFlow is planned as an observable double-entry transaction engine built with .NET, PostgreSQL and RabbitMQ. It is an educational simulator: accounts are fictional, funds are simulated, and it must not be used for real money.

The question it sets out to answer: what happens when a payment succeeds, the server crashes before returning a response, and the client retries the same payment?

## Status

Early development. The repository currently holds the accounting domain model and the API and event contracts. There is nothing to run yet, and there are no automated tests yet.

| Part | State |
| --- | --- |
| Domain model: money, accounts, journals, transfer and reversal rules | Written, compiles |
| API and event contracts | Written, compiles |
| Unit and property tests | Not started |
| PostgreSQL schema, idempotent transfers, HTTP API | Not started |
| Transactional outbox, RabbitMQ worker, reconciliation | Not started |
| Web console and Failure Lab | Not started |
| Benchmarks, observability, deployment | Not started |

## What the domain model enforces

- Amounts are 64-bit integers in minor units with checked arithmetic. An overflow throws, and so does mixing currencies.
- A journal entry cannot be constructed unless it has at least two postings, every amount is positive, and debits equal credits in each currency.
- Customer accounts are liabilities and therefore credit-normal. The system funding account is an asset and debit-normal.
- A transfer is rejected if funds are insufficient, an account is frozen, or the currencies differ.
- A transfer never changes once posted. A correction is a new transfer that points at the original, and a reversal cannot itself be reversed.

## Build

Requires the .NET 10 SDK.

```sh
dotnet build LedgerFlow.slnx
```

## Layout

- `src/LedgerFlow.Domain`: accounting rules, with no dependency on HTTP, the database or the broker
- `src/LedgerFlow.Contracts`: request and response types, problem details, versioned event payloads

## License

[MIT](LICENSE)
