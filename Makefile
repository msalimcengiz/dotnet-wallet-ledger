.PHONY: demo up down test bench chaos k8s-validate

demo:          ## Guided tour: fresh stack, 10 checked steps (first run builds the image)
	./demo/run.sh

up:            ## gateway :8095 (API docs at /scalar), 2× API, SQL Server :14331
	docker compose up -d --build --wait

down:
	docker compose --profile observability down -v

test:          ## unit tests + integration tests against a real SQL Server (Testcontainers; needs Docker)
	./dotnetw test WalletLedger.slnx

bench:         ## the three locking strategies under low and high contention (results in bench/results)
	./bench/run.sh

chaos:         ## transfers under load while API instances and SQL Server are SIGKILLed; then audits the books
	./chaos/run.sh

k8s-validate:
	docker run --rm -v $(CURDIR)/deploy/k8s:/k registry.k8s.io/kubectl:v1.34.1 kustomize /k > rendered.yaml
	docker run --rm -v $(CURDIR)/rendered.yaml:/r.yaml ghcr.io/yannh/kubeconform:latest -strict -summary /r.yaml
