#include "Event_Machine.h"

//Initialize the event machine
void event_machine_init(EVENT_MACHINE* machine, EVENT_HANDLER handler, uint8_t event_size, uint8_t queue_depth)
{
    queue_init(&machine->queue, event_size, queue_depth);
    machine->handler = handler;
}

bool event_has_events(EVENT_MACHINE* machine)
{
    //The queue's contents, not the addresses of its two pointers, which always differ (F35)
    return !queue_is_empty(&machine->queue);
}

//Adds an event to the machine
void event_push(EVENT_MACHINE* machine, void* event)
{
    queue_add_blocking(&machine->queue, event);
}

//Adds an event to the machine if there is room, without waiting; false if the queue was full (F83, F89)
bool event_try_push(EVENT_MACHINE* machine, void* event)
{
    return queue_try_add(&machine->queue, event);
}

//Processes the pending events
void event_process_queue(EVENT_MACHINE* machine, void* event_buffer, uint8_t max_events)
{
    uint8_t evt_count = 0;
    while(!queue_is_empty(&machine->queue) && evt_count++ < max_events)
    {
        queue_remove_blocking(&machine->queue, event_buffer);
        machine->handler(event_buffer);
    }
}

//Clears the stored events in the machine
void event_clear(EVENT_MACHINE* machine)
{
    machine->queue.wptr = 0;
    machine->queue.rptr = 0;
}

//Free an event machine
void event_free(EVENT_MACHINE* machine)
{
    queue_free(&machine->queue);
    machine->handler = NULL;
}