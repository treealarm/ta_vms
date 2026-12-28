// Live check of roitrc's Dapr publisher against a real sidecar: it must carry DAPR_API_TOKEN.
//   publish <topic> <payload>   exits 0 when the sidecar accepted the event
#include "grpc/dapr_publisher.h"

#include <iostream>
#include <string>

int main(int argc, char** argv)
{
    if (argc != 4)
    {
        std::cerr << "usage: dapr_publisher_live_test publish <topic> <payload>\n";
        return 2;
    }
    if (std::string(argv[1]) != "publish")
        return 2;
    DaprPublisher publisher;
    if (!publisher.enabled())
    {
        std::cerr << "publisher is not configured\n";
        return 3;
    }
    if (!publisher.publish_json(argv[2], argv[3]))
    {
        std::cerr << "publish was refused\n";
        return 1;
    }
    std::cout << "published" << std::endl;
    return 0;
}
