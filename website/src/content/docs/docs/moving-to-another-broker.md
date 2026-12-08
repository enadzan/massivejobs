---
title: Moving to another broker
description: Move MassiveJobs apps to another RabbitMQ broker or virtual host without losing the jobs waiting on the old one - scheduled jobs, retries and failed jobs - with RabbitMQ's Shovel plugin and a rolling restart.
---

Jobs wait in the broker: scheduled jobs and retries in their queues until their delivery time, failed jobs in the failed
queue. An app that simply connects to another broker leaves them behind, so moving takes the steps below.

RabbitMQ's [Shovel plugin](https://www.rabbitmq.com/docs/shovel) moves the messages: a shovel per queue takes each
message the old queue delivers and publishes it to the same queue on the new broker. A scheduled job or a retry is
delivered by the old queue when it comes due, so it moves then, and the new broker runs it at once: its delivery time
has passed.

## 1. Prepare the new broker

RabbitMQ 4.4 or later, with the virtual host and a user with the permissions MassiveJobs needs (see
[RabbitMQ](../rabbitmq/#what-massivejobs-declares)), and the management plugin on both brokers (the `-management`
images have it). Enable the Shovel plugin on the old broker:

```bash
rabbitmq-plugins enable rabbitmq_shovel rabbitmq_shovel_management
```

## 2. Declare the queues on the new broker

Copy the virtual host's definitions (the exchange, the queues with their arguments, the bindings) from the old broker
to the new one, with the management HTTP API:

```bash
curl -u admin:secret http://old-rabbit.example.com:15672/api/definitions/shop -o shop.json
curl -u admin:secret -H "content-type: application/json" -X POST --data-binary @shop.json \
  http://new-rabbit.example.com:15672/api/definitions/shop
```

Users and permissions aren't part of a virtual host's definitions: they're step 1. Don't start an app on the new broker
yet, not even to declare the queues: it would run the periodic jobs there too (see step 4).

List the queues on the old broker:

```bash
rabbitmqctl list_queues -p shop name
```

The queues to move are every `massivejobs.immediate.NN`, `massivejobs.long-running.NN`, `massivejobs.periodic` and
`massivejobs.failed`, with your `NamePrefix` in front.

## 3. Create a shovel per queue

On the old broker, in its virtual host (`shop` here), one shovel for each queue:

```bash
rabbitmqctl set_parameter -p shop shovel move-massivejobs.immediate.00 '{
  "src-uri": "amqp:///shop",
  "src-queue": "massivejobs.immediate.00",
  "src-predeclared": true,
  "dest-uri": "amqps://shop:secret@new-rabbit.example.com/shop",
  "dest-queue": "massivejobs.immediate.00",
  "dest-predeclared": true,
  "ack-mode": "on-confirm"
}'
```

- `amqp:///shop` is the old broker itself, virtual host `shop` (`amqp:///%2F` for `/`).
- `src-predeclared` and `dest-predeclared`: the shovel uses the queues MassiveJobs declared. Declaring its own would
  fail, with other arguments.
- `on-confirm`: a message leaves the old queue only once the new broker has it.

`rabbitmqctl shovel_status` shows them running, and how many messages each has moved.

## 4. Roll out the new configuration

Deploy every app with the new configuration, as a normal rolling deployment. Restart them: reloaded options apply only
to new connections (see [Hosts and credentials that change](../rabbitmq/#hosts-and-credentials-that-change)), so an app
that only reloads them stays on the old broker until its connections close. An app that hasn't restarted yet keeps
working on the old broker: what it publishes is moved by the shovels, and its workers and the shovels take turns at the
ready messages. Either way each job runs as usual, at least once. Apps that stop finish their running jobs first, as at
any shutdown.

Periodic jobs run on both brokers while old and new apps run side by side. Each broker's periodic queue has its own
active consumer, which keeps its own chain, so each periodic job runs once per broker per period until the last old app
stops (the runs moved by the shovels collapse into the new broker's chain). If a job must not run twice (an email, a
charge), stop every old app before starting the new ones instead of rolling: a gap instead of an overlap. The same goes
for `DisableConcurrentExecution`: each side knows only its own runs.

## 5. Wait until the old queues are empty

```bash
rabbitmqctl list_queues -p shop name messages messages_ready
```

`messages` counts the messages waiting for their delivery time, `messages_ready` doesn't: the old queues are empty when
`messages` is 0 for each. Scheduled jobs can be due far ahead, and the default retry delays reach days, so the shovels
may have to keep running for a while: until the last one comes due.

## 6. Remove the shovels

```bash
rabbitmqctl clear_parameter -p shop shovel move-massivejobs.immediate.00
```

Then the old broker can go.
