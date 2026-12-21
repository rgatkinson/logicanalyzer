#include "LogicAnalyzer_Board_Settings.h"

#ifdef USE_CYGW_WIFI

#include "Event_Machine.h"
#include "Shared_Buffers.h"
#include "LogicAnalyzer_WiFi.h"
#include "LogicAnalyzer_Structs.h"
#include <stdio.h>
#include <string.h>
#include "pico/stdlib.h"
#include "pico/cyw43_arch.h"
#include "pico/multicore.h"
#include "hardware/adc.h"
#include "hardware/gpio.h"
#include "hardware/flash.h"
#include "lwip/pbuf.h"
#include "lwip/tcp.h"
#include "lwip/dhcp.h"

EVENT_FROM_FRONTEND frontendEventBuffer;
WIFI_STATE_MACHINE currentState = VALIDATE_SETTINGS;
ip_addr_t address;
struct tcp_pcb* serverPcb;
struct tcp_pcb* clientPcb;

bool apConnected = false;
bool boot = false;

//Whether cyw43_arch_init succeeded (F35)
static bool cywUp = false;

//How often the WiFi link is checked once the server runs (F90)
#define LINK_CHECK_MS 1000

#define LED_ON() cyw43_arch_gpio_put(CYW43_WL_GPIO_LED_PIN, 1)
#define LED_OFF() cyw43_arch_gpio_put(CYW43_WL_GPIO_LED_PIN, 0)

void getPowerStatus()
{
    EVENT_FROM_WIFI evtPower;
    evtPower.event = POWER_STATUS_DATA;
    evtPower.dataLength = sizeof(POWER_STATUS);
    POWER_STATUS* status = (POWER_STATUS*)&evtPower.data;
    
    adc_init();

    uint32_t oldInt = save_and_disable_interrupts();
    uint32_t old_pad = pads_bank0_hw->io[29];
    uint32_t old_ctrl = io_bank0_hw->io[29].ctrl;

    adc_gpio_init(29);
    adc_select_input(3);

    sleep_ms(100);

    const float conversion_factor = 3.3f / (1 << 12);
    status->vsysVoltage = adc_read() * conversion_factor * 3;

    gpio_init(29);

    pads_bank0_hw->io[29] = old_pad;
    io_bank0_hw->io[29].ctrl = old_ctrl;
    restore_interrupts(oldInt);

    status->vbusConnected = cyw43_arch_gpio_get(2);
    
    event_push(&wifiToFrontend, &evtPower);

}

void readSettings()
{
    wifiSettings = *((volatile WIFI_SETTINGS*)(FLASH_SETTINGS_ADDRESS));
}

void stopServer()
{
    if(serverPcb == NULL)
        return;

    tcp_close(serverPcb);
    serverPcb = NULL;
}

//Lets go of the client. When the pcb is still lwIP's to free (its error callback has not run), it is closed, or
//aborted if it cannot be closed: true then, and a receive callback must return ERR_ABRT (F84). The state goes
//back to waiting only if there was a client, so that a settings change in progress is not undone (F28)
bool killClient()
{
    bool aborted = false;

    if(clientPcb != NULL)
    {
        tcp_arg(clientPcb, NULL);
        tcp_recv(clientPcb, NULL);
        tcp_err(clientPcb, NULL);

        if(tcp_close(clientPcb) != ERR_OK)
        {
            tcp_abort(clientPcb);
            aborted = true;
        }

        clientPcb = NULL;
        currentState = WAITING_TCP_CLIENT;
    }

    return aborted;
}

//Tells the frontend the client has gone: once per client, from wherever it was noticed (F83)
void reportDisconnected()
{
    EVENT_FROM_WIFI evt;
    evt.event = DISCONNECTED;
    event_push(&wifiToFrontend, &evt);
}

void sendData(uint8_t* data, uint8_t len)
{
    //No client: its loss was reported when it went, and the data has nowhere to go. Writing to a NULL pcb failed
    //and reported it again on every send, filling the frontend's queue until both cores blocked (F83)
    if(clientPcb == NULL)
        return;

    while(clientPcb && tcp_sndbuf(clientPcb) < len)
    {
        cyw43_arch_poll();
        sleep_ms(1);
    }

    if(clientPcb == NULL)
        return;

    //Out of memory for now is waited out, not taken for a lost client (F91)
    err_t err;

    while((err = tcp_write(clientPcb, data, len, TCP_WRITE_FLAG_COPY)) == ERR_MEM && clientPcb)
    {
        cyw43_arch_poll();
        sleep_ms(1);
    }

    if(clientPcb == NULL)
        return;

    if(err != ERR_OK)
    {
        killClient();
        reportDisconnected();
        return;
    }

    //Sent now, rather than when lwIP's timer next runs, up to half a second later (F91)
    tcp_output(clientPcb);
}

//lwIP has already freed the pcb when it calls this: only forget it (F82). Closing it here freed it again
void serverError(void *arg, err_t err)
{
    if(clientPcb == NULL)
        return;

    clientPcb = NULL;
    currentState = WAITING_TCP_CLIENT;
    reportDisconnected();
}

err_t serverReceiveData(void *arg, struct tcp_pcb *tpcb, struct pbuf *p, err_t err)
{
    EVENT_FROM_WIFI evt;

    //Client disconnected
    if(!p || p->tot_len == 0)
    {
        if(p)
            pbuf_free(p);

        bool aborted = killClient();
        reportDisconnected();

        //ERR_ABRT only if the pcb was aborted: after a close it made lwIP skip freeing the pcb, which leaked, and
        //after five the device took no more connections (F84)
        return aborted ? ERR_ABRT : ERR_OK;
    }

    uint16_t left = p->tot_len;
    uint16_t pos = 0;

    while(left)
    {
        uint8_t copy = left > 128 ? 128 : left;
        evt.event = DATA_RECEIVED;
        evt.dataLength = copy;
        pbuf_copy_partial(p, evt.data, copy, pos);
        event_push(&wifiToFrontend, &evt);
        pos += copy;
        left -= copy;
    }

    //The data taken reopens the receive window: without this it closed after about 11.7 KB, and the device heard
    //nothing more from the client (F85)
    tcp_recved(tpcb, p->tot_len);
    pbuf_free(p);

    return ERR_OK;

}

err_t acceptConnection(void *arg, struct tcp_pcb *client_pcb, err_t err)
{
    if (err != ERR_OK || client_pcb == NULL || clientPcb != NULL || currentState != WAITING_TCP_CLIENT)
        return ERR_VAL;

    clientPcb = client_pcb;

    tcp_recv(clientPcb, serverReceiveData);
    tcp_err(clientPcb, serverError);

    //Keepalive probes after 10 s of silence, 4 of them 3 s apart: a client that vanished without closing is then
    //dropped (serverError), where before it held the only client slot for good (F86)
    ip_set_option(clientPcb, SOF_KEEPALIVE);
    clientPcb->keep_idle = 10000;
    clientPcb->keep_intvl = 3000;
    clientPcb->keep_cnt = 4;

    currentState = TCP_CLIENT_CONNECTED;

    EVENT_FROM_WIFI evt;
    evt.event = CONNECTED;
    event_push(&wifiToFrontend, &evt);

    return ERR_OK;
}

//True once the server listens. A pcb that cannot be bound or listen is closed rather than leaked, and a failed
//tcp_new is caught; the result was undefined, falling off the end (F88)
bool tryStartServer()
{
    struct tcp_pcb* pcb = tcp_new_ip_type(IPADDR_TYPE_V4);

    if(pcb == NULL)
        return false;

    if(tcp_bind(pcb, &address, wifiSettings.port) != ERR_OK)
    {
        tcp_close(pcb);
        return false;
    }

    serverPcb = tcp_listen_with_backlog(pcb, 1);

    if(!serverPcb)
    {
        tcp_close(pcb);
        return false;
    }

    tcp_accept(serverPcb, acceptConnection);
    return true;
}

bool tryConnectAP()
{
    if(cyw43_arch_wifi_connect_timeout_ms((const char*)wifiSettings.apName, (const char*)wifiSettings.passwd, CYW43_AUTH_WPA2_AES_PSK, 10000))
        return false;

    //The saved address, kept: DHCP, which gave the interface its first address, is stopped, or it restored its
    //lease at the first renewal and dropped the client; its mask and gateway are kept. An address that does not
    //parse leaves the DHCP lease in use, where it was set to 0.0.0.0 (F87). (A network without DHCP still cannot
    //be joined: the SDK's connect waits for an address)
    struct netif* staNetif = &cyw43_state.netif[CYW43_ITF_STA];
    ip_addr_t savedAddress;

    if(ipaddr_aton((const char*)wifiSettings.ipAddress, &savedAddress))
    {
        ip4_addr_t mask = *netif_ip4_netmask(staNetif);
        ip4_addr_t gateway = *netif_ip4_gw(staNetif);

        dhcp_stop(staNetif);
        netif_set_addr(staNetif, ip_2_ip4(&savedAddress), &mask, &gateway);
        address = savedAddress;
    }
    else
        ip_addr_copy(address, staNetif->ip_addr);

    apConnected = true;

    return true;
}

void disconnectAP()
{
    if(!apConnected)
        return;
        
    cyw43_wifi_leave(&cyw43_state, 0);
    apConnected = false;

}

void processWifiMachine()
{
    switch (currentState)
    {
        case VALIDATE_SETTINGS:
            {
                if(!boot)
                    readSettings();

                boot = true;

                uint16_t checksum = 0;

                for(int buc = 0; buc < 33; buc++)
                    checksum += wifiSettings.apName[buc];

                for(int buc = 0; buc < 64; buc++)
                    checksum += wifiSettings.passwd[buc];

                for(int buc = 0; buc < 16; buc++)
                    checksum += wifiSettings.ipAddress[buc];

                checksum += wifiSettings.port;

                checksum += 0x0f0f;

                if(wifiSettings.checksum == checksum)
                    currentState = CONNECTING_AP;
                else
                    currentState = WAITING_SETTINGS;
            }
            break;

        case CONNECTING_AP:
            if(tryConnectAP())
                currentState = STARTING_TCP_SERVER;
            break;
        case STARTING_TCP_SERVER:
            if(tryStartServer())
                currentState = WAITING_TCP_CLIENT;
            break;
        default:
            break;
    }
}

void frontendEvent(void* event)
{
    //Without the CYW43 module nothing here can be done (runWiFiCore)
    if(!cywUp)
        return;

    EVENT_FROM_FRONTEND* evt = (EVENT_FROM_FRONTEND*)event;
    switch(evt->event)
    {
        case LED_ON:
            LED_ON();
            break;

        case LED_OFF:
            LED_OFF();
            break;
        case CONFIG_RECEIVED:
            {
                //A client dropped here is reported, as any other, so that the frontend listens to USB again (F83)
                bool hadClient = clientPcb != NULL;
                killClient();

                if(hadClient)
                    reportDisconnected();

                stopServer();
                disconnectAP();
                currentState = VALIDATE_SETTINGS;
            }
            break;

        case SEND_DATA:
            sendData(evt->data, evt->dataLength);
            break;
        
        case GET_POWER_STATUS:
            getPowerStatus();
            break;
    }
}

void runWiFiCore()
{
    event_machine_init(&frontendToWifi, frontendEvent, sizeof(EVENT_FROM_FRONTEND), 8);
    multicore_lockout_victim_init();
    cywUp = cyw43_arch_init() == 0;

    if(cywUp)
        cyw43_arch_enable_sta_mode();

    EVENT_FROM_WIFI evtRdy;
    evtRdy.event = CYW_READY;
    event_push(&wifiToFrontend, &evtRdy);

    //Without the CYW43 module there is no WiFi and no LED (F35). Ready is reported all the same, so that core 0 goes
    //on to serve USB, and its events are still taken from the queue, so that one it pushes and waits on never blocks
    //it; frontendEvent ignores them.
    if(!cywUp)
        while(true)
            event_process_queue(&frontendToWifi, &frontendEventBuffer, 8);

    absolute_time_t nextLinkCheck = make_timeout_time_ms(LINK_CHECK_MS);

    while(true)
    {
        event_process_queue(&frontendToWifi, &frontendEventBuffer, 8);
        processWifiMachine();
        if(currentState > CONNECTING_AP)
            cyw43_arch_poll();

        //Once the server runs, the link is looked at now and then, and rejoined if it went: nothing did, so a device
        //whose AP restarted stayed unreachable until reset (F90)
        if(currentState >= WAITING_TCP_CLIENT && time_reached(nextLinkCheck))
        {
            nextLinkCheck = make_timeout_time_ms(LINK_CHECK_MS);

            if(cyw43_tcpip_link_status(&cyw43_state, CYW43_ITF_STA) != CYW43_LINK_UP)
            {
                bool hadClient = clientPcb != NULL;
                killClient();

                if(hadClient)
                    reportDisconnected();

                stopServer();
                disconnectAP();
                currentState = CONNECTING_AP;
            }
        }
    }
}

#endif